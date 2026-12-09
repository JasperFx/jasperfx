using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Services;
using JasperFx.RuntimeCompiler;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace CodegenTests.Services;

// jasperfx#1380: a plain parameter took the type's last registration as its default, keyed ones
// included. With a keyed registration after the unkeyed one, the generated code injected the keyed
// instance with [FromKeyedServices], where IServiceProvider would have returned the unkeyed one.
public class unkeyed_parameter_after_a_keyed_registration
{
    private readonly ITestOutputHelper _output;
    private readonly ServiceCollection theServices = new();

    public unkeyed_parameter_after_a_keyed_registration(ITestOutputHelper output)
    {
        _output = output;
    }

    private (string Code, ServiceContainer Graph) generate(Type handlerType, bool viaConstructor)
    {
        var graph = new ServiceContainer(theServices, theServices.BuildServiceProvider());

        var assembly = new GeneratedAssembly(new GenerationRules());
        var type = assembly.AddType(handlerType.Name + "Harness", typeof(ServiceHarness<StoreResult>));
        var buildMethod = type.MethodFor("Build");

        var call = new MethodCall(handlerType, "Handle");

        if (viaConstructor)
        {
            foreach (var frame in graph.TryCreateConstructorFrames(new[] { call }))
            {
                buildMethod.Frames.Add(frame);
            }
        }

        buildMethod.Frames.Add(call);
        buildMethod.Frames.Code("return {0};", call.ReturnVariable!);

        var source = new ServiceCollectionServerVariableSource(graph);
        source.StartNewType();
        source.StartNewMethod();

        var code = assembly.GenerateCode(source);
        _output.WriteLine(code);
        return (code, graph);
    }

    private StoreResult build(string code, ServiceContainer graph)
    {
        var compiler = new AssemblyGenerator();
        compiler.ReferenceAssembly(GetType().Assembly);
        var builtType = compiler.Generate(code).ExportedTypes.Single();

        return ((ServiceHarness<StoreResult>)graph.QuickBuild(builtType)).Build();
    }

    [Theory]
    [InlineData(typeof(UnkeyedMethodHandler), false)]
    [InlineData(typeof(UnkeyedCtorHandler), true)]
    public void a_singleton_resolves_the_unkeyed_registration(Type handlerType, bool viaConstructor)
    {
        theServices.AddSingleton<IStore>(new Store("unkeyed"));
        theServices.AddKeyedSingleton<IStore>("jobs", new Store("keyed"));

        var (code, graph) = generate(handlerType, viaConstructor);

        code.ShouldNotContain("FromKeyedServices");
        build(code, graph).Store.Name.ShouldBe("unkeyed");
    }

    [Theory]
    [InlineData(typeof(UnkeyedMethodHandler), false)]
    [InlineData(typeof(UnkeyedCtorHandler), true)]
    public void a_scoped_service_resolves_the_unkeyed_registration(Type handlerType, bool viaConstructor)
    {
        theServices.AddScoped<IStore, AStore>();
        theServices.AddKeyedScoped<IStore, BStore>("jobs");

        var (code, graph) = generate(handlerType, viaConstructor);

        code.ShouldNotContain("BStore");
        build(code, graph).Store.ShouldBeOfType<AStore>();
    }
}

public class UnkeyedMethodHandler
{
    public static StoreResult Handle(IStore store) => new(store);
}

public class UnkeyedCtorHandler
{
    private readonly IStore _store;

    public UnkeyedCtorHandler(IStore store)
    {
        _store = store;
    }

    public StoreResult Handle() => new(_store);
}
