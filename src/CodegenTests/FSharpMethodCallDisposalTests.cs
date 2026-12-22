using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using Shouldly;

namespace CodegenTests;

/// <summary>
///     jasperfx#1494: <see cref="MethodCall.GenerateFSharpCode"/> must honor
///     <see cref="DisposalMode.UsingBlock"/> by emitting F# <c>use</c> / <c>use!</c>
///     instead of <c>let</c> / <c>let!</c>, matching the C# <c>using</c> / <c>await using</c> path.
/// </summary>
/// <remarks>
///     F# disposal semantics checked here:
///     <list type="bullet">
///         <item>Synchronous body: <c>use</c> requires <see cref="IDisposable"/>.</item>
///         <item>Inside <c>task { }</c>: <c>use</c> / <c>use!</c> accept <see cref="IDisposable"/> or <see cref="IAsyncDisposable"/>.</item>
///         <item>A type that implements both prefers <see cref="IAsyncDisposable"/> inside <c>task { }</c>, matching C# <c>await using</c>.</item>
///     </list>
/// </remarks>
public class FSharpMethodCallDisposalTests
{
    private static string Generate(MethodCall call, AsyncMode asyncMode = AsyncMode.None)
    {
        var method = GeneratedMethod.ForNoArg("Test");
        method.AsyncMode = asyncMode;
        var writer = new SourceWriter();
        call.GenerateFSharpCode(method, writer);
        return writer.Code();
    }

    private static MethodCall Call(string methodName)
    {
        return new MethodCall(typeof(FSharpDisposalTarget), methodName)
        {
            Target = Variable.For<FSharpDisposalTarget>("target")
        };
    }

    [Fact]
    public void sync_idisposable_using_block_emits_use()
    {
        var call = Call(nameof(FSharpDisposalTarget.GetDisposable));
        var name = call.ReturnVariable!.Usage;

        var code = Generate(call);

        code.ShouldContain($"use {name} = target.GetDisposable()");
        code.ShouldNotContain($"let {name} =");
    }

    [Fact]
    public void sync_idisposable_disposal_none_emits_let()
    {
        var call = Call(nameof(FSharpDisposalTarget.GetDisposable));
        call.DisposalMode = DisposalMode.None;
        var name = call.ReturnVariable!.Usage;

        var code = Generate(call);

        code.ShouldContain($"let {name} = target.GetDisposable()");
        code.ShouldNotContain($"use {name} =");
    }

    [Fact]
    public void async_idisposable_using_block_emits_use_bang()
    {
        var call = Call(nameof(FSharpDisposalTarget.GetDisposableAsync));
        var name = call.ReturnVariable!.Usage;

        var code = Generate(call, AsyncMode.AsyncTask);

        code.ShouldContain($"use! {name} = target.GetDisposableAsync()");
        code.ShouldNotContain($"let! {name} =");
    }

    [Fact]
    public void async_idisposable_disposal_none_emits_let_bang()
    {
        var call = Call(nameof(FSharpDisposalTarget.GetDisposableAsync));
        call.DisposalMode = DisposalMode.None;
        var name = call.ReturnVariable!.Usage;

        var code = Generate(call, AsyncMode.AsyncTask);

        code.ShouldContain($"let! {name} = target.GetDisposableAsync()");
        code.ShouldNotContain($"use! {name} =");
    }

    [Fact]
    public void sync_call_returning_idisposable_inside_task_block_emits_use()
    {
        var call = Call(nameof(FSharpDisposalTarget.GetDisposable));
        var name = call.ReturnVariable!.Usage;

        var code = Generate(call, AsyncMode.AsyncTask);

        code.ShouldContain($"use {name} = target.GetDisposable()");
        code.ShouldNotContain($"let {name} =");
    }

    [Fact]
    public void async_iasyncdisposable_using_block_emits_use_bang()
    {
        var call = Call(nameof(FSharpDisposalTarget.GetAsyncDisposableAsync));
        var name = call.ReturnVariable!.Usage;

        var code = Generate(call, AsyncMode.AsyncTask);

        code.ShouldContain($"use! {name} = target.GetAsyncDisposableAsync()");
        code.ShouldNotContain($"let! {name} =");
    }

    [Fact]
    public void sync_call_returning_iasyncdisposable_inside_task_block_emits_use()
    {
        // Inside task { }, F# `use` binds IAsyncDisposable and disposes via DisposeAsync.
        var call = Call(nameof(FSharpDisposalTarget.GetAsyncDisposable));
        var name = call.ReturnVariable!.Usage;

        var code = Generate(call, AsyncMode.AsyncTask);

        code.ShouldContain($"use {name} = target.GetAsyncDisposable()");
        code.ShouldNotContain($"let {name} =");
    }

    [Fact]
    public void iasyncdisposable_disposal_none_inside_task_block_emits_let()
    {
        var call = Call(nameof(FSharpDisposalTarget.GetAsyncDisposable));
        call.DisposalMode = DisposalMode.None;
        var name = call.ReturnVariable!.Usage;

        var code = Generate(call, AsyncMode.AsyncTask);

        code.ShouldContain($"let {name} = target.GetAsyncDisposable()");
        code.ShouldNotContain($"use {name} =");
    }

    [Fact]
    public void type_implementing_both_interfaces_inside_task_block_emits_use_bang()
    {
        // F# task-builder Using prefers IAsyncDisposable when both interfaces are present,
        // matching C# `await using`.
        var call = Call(nameof(FSharpDisposalTarget.GetDualDisposableAsync));
        var name = call.ReturnVariable!.Usage;

        var code = Generate(call, AsyncMode.AsyncTask);

        code.ShouldContain($"use! {name} = target.GetDualDisposableAsync()");
        code.ShouldNotContain($"let! {name} =");
    }

    [Fact]
    public void type_implementing_both_interfaces_sync_emits_use()
    {
        var call = Call(nameof(FSharpDisposalTarget.GetDualDisposable));
        var name = call.ReturnVariable!.Usage;

        var code = Generate(call);

        code.ShouldContain($"use {name} = target.GetDualDisposable()");
        code.ShouldNotContain($"let {name} =");
    }

    [Fact]
    public void iasyncdisposable_only_in_sync_body_stays_a_let_binding()
    {
        // Outside a computation expression, F# `use` requires IDisposable. An IAsyncDisposable-only
        // return in a synchronous body cannot be bound with `use`.
        var call = Call(nameof(FSharpDisposalTarget.GetAsyncDisposable));
        var name = call.ReturnVariable!.Usage;

        var code = Generate(call);

        code.ShouldContain($"let {name} = target.GetAsyncDisposable()");
        code.ShouldNotContain($"use {name} =");
    }

    [Fact]
    public void async_return_from_last_node_does_not_emit_use()
    {
        var call = Call(nameof(FSharpDisposalTarget.GetDisposableAsync));
        call.ReturnAction = ReturnAction.Return;

        var code = Generate(call, AsyncMode.ReturnFromLastNode);

        code.ShouldContain("target.GetDisposableAsync()");
        code.ShouldNotContain("use");
        code.ShouldNotContain("let");
    }

    [Fact]
    public void non_disposable_return_still_emits_let()
    {
        var call = new MethodCall(typeof(MethodTarget), nameof(MethodTarget.Add))
        {
            Target = Variable.For<MethodTarget>("target")
        };
        call.Arguments[0] = Variable.For<int>("x");
        call.Arguments[1] = Variable.For<int>("y");
        var name = call.ReturnVariable!.Usage;

        var code = Generate(call);

        code.ShouldContain($"let {name} = target.Add(x, y)");
        code.ShouldNotContain($"use {name} =");
    }
}

public class FSharpDisposalTarget
{
    public DisposableThing GetDisposable() => new();

    public Task<DisposableThing> GetDisposableAsync() => Task.FromResult(new DisposableThing());

    public AsyncDisposableOnlyThing GetAsyncDisposable() => new();

    public Task<AsyncDisposableOnlyThing> GetAsyncDisposableAsync() =>
        Task.FromResult(new AsyncDisposableOnlyThing());

    public DualDisposableThing GetDualDisposable() => new();

    public Task<DualDisposableThing> GetDualDisposableAsync() => Task.FromResult(new DualDisposableThing());
}

public class AsyncDisposableOnlyThing : IAsyncDisposable
{
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

public class DualDisposableThing : IDisposable, IAsyncDisposable
{
    public void Dispose()
    {
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
