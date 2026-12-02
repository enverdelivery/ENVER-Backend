using System.Reflection;
using Enver.API.Features.Orders.Application;
using Enver.API.Features.Orders.Core;

namespace Enver.Testing;

// Access the internal port without exporting production types or changing assembly visibility.
public class RewardStoreProbe : DispatchProxy
{
    public static Type Port { get; } = typeof(OrderRewardService).Assembly.GetType(
        "Enver.API.Features.Orders.Application.IOrderRewardStore", throwOnError: true)!;

    public static RewardStoreProbe Create() => (RewardStoreProbe)Create(Port, typeof(RewardStoreProbe));
    public Func<MethodInfo, object?[], object> Handle { get; set; } = null!;

    protected override object Invoke(MethodInfo? targetMethod, object?[]? args) => Handle(targetMethod!, args!);

    public static object Result(MethodInfo method, string status, Order? order = null, decimal? delta = null)
    {
        var type = method.ReturnType.GenericTypeArguments[0];
        var ctor = type.GetConstructors().Single();
        var value = ctor.Invoke([Enum.Parse(ctor.GetParameters()[0].ParameterType, status), order, delta]);
        return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(type).Invoke(null, [value])!;
    }

    public static async Task<object> ResultAsync(object pending)
    {
        var task = pending as Task ?? (Task)pending.GetType().GetMethod("AsTask")!.Invoke(pending, null)!;
        await task;
        return task.GetType().GetProperty("Result")!.GetValue(task)!;
    }
}
