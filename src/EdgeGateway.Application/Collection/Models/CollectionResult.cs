// 业务说明：本应用模块编排设备采集、数据处理与实时快照的业务流程，集中执行规则校验并通过抽象接口调用运行能力。
namespace EdgeGateway.Application.Collection.Models;

/// <summary>承载设备数据采集、处理和快照操作的状态和结果，使调用方能区分成功、拒绝与可恢复失败。 原有设计说明：Describes one polling cycle, including partial point failures and link health.</summary>
public sealed record CollectionResult(
    IReadOnlyList<CollectedData> Values,
    int RequestedCount,
    int SuccessCount,
    int FailureCount,
    bool ConnectionHealthy,
    TimeSpan Duration)
{
    /// <summary>
    /// 根据采集结果构造带有质量和时间信息的统一返回对象。
    /// </summary>
    public static CollectionResult Create(
        IReadOnlyList<CollectedData> values,
        int requestedCount,
        bool connectionHealthy,
        TimeSpan duration)
    {
        requestedCount = Math.Max(0, requestedCount);
        var successCount = Math.Min(requestedCount, values.Count(value => value.Quality == DataQuality.Good));
        return new CollectionResult(
            values,
            requestedCount,
            successCount,
            Math.Max(0, requestedCount - successCount),
            connectionHealthy,
            duration);
    }
}
