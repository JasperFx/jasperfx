using System.Reflection;
using System.Runtime.CompilerServices;
using JasperFx.Events;
using Shouldly;

namespace EventTests;

/// <summary>
/// jasperfx#1338: JasperFx.Events is compiled with runtime-async on net11.0 only when a build opts in with
/// -p:JasperFxRuntimeAsync=true (Directory.Build.props), which also defines JASPERFX_RUNTIME_ASYNC. By default it is
/// not, because crossgen2 crashes compiling EventSlice`2.RESUME_PublishMessagesAsync, so a ReadyToRun publish of any
/// net11.0 app referencing JasperFx.Events failed (dotnet/runtime#137734). Never on net10.0. CodegenTests'
/// runtime_async_defaults covers JasperFx and JasperFx.RuntimeCompiler the same way.
/// </summary>
public class RuntimeAsyncDefaultTests
{
    // MethodImplAttributes.Async, the flag the compiler sets on a runtime-async method
    private const MethodImplAttributes AsyncFlag = (MethodImplAttributes)0x2000;

    [Fact]
    public void jasperfx_events_is_compiled_with_runtime_async_only_when_opted_in_on_net11()
    {
        var types = typeof(IEvent).Assembly.GetTypes();

        var runtimeAsyncMethods = types
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance |
                                          BindingFlags.Static | BindingFlags.DeclaredOnly))
            .Count(m => (m.MethodImplementationFlags & AsyncFlag) != 0);

        var stateMachines = types
            .Where(t => typeof(IAsyncStateMachine).IsAssignableFrom(t) && t.IsDefined(typeof(CompilerGeneratedAttribute)))
            .ToArray();

#if NET11_0_OR_GREATER && JASPERFX_RUNTIME_ASYNC
        runtimeAsyncMethods.ShouldBeGreaterThan(0);

        // Async iterators are not converted by runtime-async, so only their state machines remain
        stateMachines.Where(t => !isAsyncIteratorStateMachine(t)).ShouldBeEmpty();
#else
        runtimeAsyncMethods.ShouldBe(0);
        stateMachines.ShouldNotBeEmpty();
#endif
    }

    // An async iterator's state machine also implements IAsyncEnumerator<T>
    private static bool isAsyncIteratorStateMachine(Type type) =>
        type.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IAsyncEnumerator<>));
}
