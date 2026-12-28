using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Reflection;
using JasperFx.CommandLine.Parsing;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Spectre.Console;

namespace JasperFx.CommandLine.Help;

public class UsageGraph
{
    private readonly List<ITokenHandler> _handlers;
    private readonly Type _inputType;
    private readonly IList<CommandUsage> _usages = new List<CommandUsage>();
    private readonly Lazy<IEnumerable<CommandUsage>> _validUsages;

    [RequiresUnreferencedCode("Walks commandType to derive its input type and reads input-type properties / fields via InputParser.GetHandlers. The source-generated handler registry (GeneratedParserRegistry) is used when present.")]
    [RequiresDynamicCode("InputParser.BuildHandler closes generic List<T> for enumerable arguments / flags when falling back from the generated registry.")]
    public UsageGraph(Type commandType)
        : this(commandType, commandType.FindInterfaceThatCloses(typeof(IJasperFxCommand<>))!.GetTypeInfo()
            .GetGenericArguments().First())
    {
    }

    /// <summary>
    ///     Builds the usage graph from an input type the caller already knows statically,
    ///     so no interface walk over the command type is needed (jasperfx#1141).
    /// </summary>
    [RequiresUnreferencedCode("Reads input-type properties / fields via InputParser.GetHandlers when no source-generated parser is registered.")]
    [RequiresDynamicCode("InputParser.BuildHandler closes generic List<T> for enumerable arguments / flags when falling back from the generated registry.")]
    public UsageGraph(Type commandType, Type inputType)
    {
        _inputType = inputType;

        CommandName = CommandFactory.CommandNameFor(commandType);
        commandType.ForAttribute<DescriptionAttribute>(att => { Description = att.Description; });

        if (Description == null)
        {
            Description = commandType.Name;
        }

        _handlers = GeneratedParserRegistry.TryGetHandlers(_inputType)
                    ?? InputParser.GetHandlers(_inputType);

        _validUsages = new Lazy<IEnumerable<CommandUsage>>(() =>
        {
            if (_usages.Any())
            {
                return _usages;
            }

            var usage = new CommandUsage
            {
                Description = Description,
                Arguments = _handlers.OfType<Argument>(),
                ValidFlags = _handlers.Where(x => !(x is Argument))
            };

            return new[] { usage };
        });
    }

    public IEnumerable<ITokenHandler> Handlers => _handlers;

    public string CommandName { get; }

    public IEnumerable<Argument> Arguments => _handlers.OfType<Argument>();

    public IEnumerable<ITokenHandler> Flags
    {
        get { return _handlers.Where(x => !(x is Argument)); }
    }

    public IEnumerable<CommandUsage> Usages => _validUsages.Value;

    public string Description { get; private set; }

    [RequiresUnreferencedCode("Delegates to ICommandCreator.CreateModel which instantiates _inputType via reflection.")]
    public object BuildInput(Queue<string> tokens, ICommandCreator creator)
    {
        var model = creator.CreateModel(_inputType);
        var responding = new List<ITokenHandler>();

        while (tokens.Any())
        {
            var handler = _handlers.FirstOrDefault(h => h.Handle(model, tokens));
            if (handler == null)
            {
                if (JasperFxEnvironment.AutoStartHost && InputParser.IsFlag(tokens.Peek()))
                {
                    // Skip unrecognized flags when AutoStartHost is true, as
                    // WebApplicationFactory may pass additional flags that JasperFx
                    // does not recognize
                    var skipped = tokens.Dequeue();

                    // If the flag doesn't contain '=' and the next token is not a flag,
                    // skip the value token as well
                    if (!skipped.Contains('=') && tokens.Any() && !tokens.NextIsFlag())
                    {
                        tokens.Dequeue();
                    }

                    continue;
                }

                throw new InvalidUsageException("Unknown argument or flag for value " + tokens.Peek());
            }

            responding.Add(handler);
        }

        if (!IsValidUsage(responding))
        {
            throw new InvalidUsageException();
        }

        return model;
    }

    public bool IsValidUsage(IEnumerable<ITokenHandler> handlers)
    {
        return _validUsages.Value.Any(x => x.IsValidUsage(handlers));
    }

    public void WriteUsages(string appName)
    {
        if (!Usages.Any())
        {
            AnsiConsole.MarkupLine("[gray]No documentation for this command[/]");
            return;
        }

        // Descriptions, names and usages are the application's text, not Spectre markup: a description that says
        // "[assembly: ...]" must not be read as a style tag (wolverine#7034).
        var tree = new Tree(new Markup($"[bold]{CommandName.EscapeMarkup()}[/] - [italic]{Description.EscapeMarkup()}[/]"));

        foreach (var usage in Usages)
        {
            var usageNode = tree.AddNode(usage.Description.EscapeMarkup());
            var text =
                $"[italic]{appName.EscapeMarkup()} {CommandName.EscapeMarkup()}[/] {usage.Arguments.Select(x => x.ToUsageDescription()).Join(" ").EscapeMarkup()}";
            var execution = usageNode.AddNode(text);
            foreach (var flag in usage.ValidFlags)
                execution.AddNode(new Markup($"[cyan]{flag.ToUsageDescription().EscapeMarkup()}[/]"));
        }

        AnsiConsole.Write(tree);
        AnsiConsole.WriteLine();

        var table = new Table
        {
            Border = TableBorder.SimpleHeavy
        };

        table.AddColumns("Usage", "Description");
        table.Columns[0].Alignment = Justify.Right;

        foreach (var argument in Arguments) table.AddRow(argument.MemberName.ToLowerInvariant().EscapeMarkup(), argument.Description.EscapeMarkup());

        foreach (var flag in Flags) table.AddRow(flag.ToUsageDescription().EscapeMarkup(), flag.Description.EscapeMarkup());

        AnsiConsole.Write(table);
    }

    public UsageExpression<T> AddUsage<T>(string description)
    {
        return new UsageExpression<T>(this, description);
    }

    public CommandUsage? FindUsage(string description)
    {
        return _usages.FirstOrDefault(x => x.Description == description);
    }

    public class UsageExpression<T>
    {
        private readonly CommandUsage _commandUsage;
        private readonly UsageGraph _parent;

        public UsageExpression(UsageGraph parent, string description)
        {
            _parent = parent;

            _commandUsage = new CommandUsage
            {
                Description = description,
                Arguments = new Argument[0],
                ValidFlags = _parent.Handlers.Where(x => !x.GetType().CanBeCastTo<Argument>()).ToArray() // Hokum.
            };

            _parent._usages.Add(_commandUsage);
        }

        /// <summary>
        ///     Just expresses that this usage has no arguments
        /// </summary>
        public UsageExpression<T> NoArguments()
        {
            return Arguments();
        }


        /// <summary>
        ///     The valid arguments for this command usage in exact order
        /// </summary>
        /// <param name="properties"></param>
        /// <returns></returns>
        public UsageExpression<T> Arguments(params Expression<Func<T, object>>[] properties)
        {
            _commandUsage.Arguments =
                properties.Select(
                    expr =>
                    {
                        var member = FindMembers.Determine(expr).Last();

                        return _parent.Handlers.FirstOrDefault(x => x.MemberName == member.Name);
                    }).OfType
                    <Argument>();

            return this;
        }

        /// <summary>
        ///     Optional, use this to limit the flags that are valid with this usage.  If this method is not called,
        ///     the CLI support assumes that every possible flag from the input type is valid
        /// </summary>
        /// <param name="properties"></param>
        public void ValidFlags(params Expression<Func<T, object>>[] properties)
        {
            _commandUsage.ValidFlags =
                properties.Select(
                    expr =>
                    {
                        var finder = new FindMembers();
                        finder.Visit(expr);
                        var member = finder.Members.Last();

                        return _parent.Handlers.FirstOrDefault(x => x.MemberName == member.Name);
                    }).ToArray()!;
        }
    }
}

#if !NET451
public static class ReflectionExtensions
{
    public static Type[] GetGenericArguments(this TypeInfo typeInfo)
    {
        var arguments = typeInfo.IsGenericTypeDefinition
            ? typeInfo.GenericTypeParameters
            : typeInfo.GenericTypeArguments;

        return arguments.ToArray();
    }
}
#endif