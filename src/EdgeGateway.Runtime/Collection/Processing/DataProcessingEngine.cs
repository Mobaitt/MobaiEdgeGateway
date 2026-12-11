// 业务说明：本运行时模块负责设备采集、数据处理与实时快照的调度和状态维护，协调异步任务并保证配置变更与设备生命周期一致。
using EdgeGateway.Application.Abstractions.Rules;
using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Application.Diagnostics;
using System.Diagnostics;

namespace EdgeGateway.Runtime.Collection.Processing;

/// <summary>按点位配置执行质量检查、转换和计算规则，并为每个采样值返回明确的接受或拒绝结果。</summary>
internal sealed class DataProcessingEngine(IRuleEngine ruleEngine)
{
    /// <summary>
    /// 执行采集数据质量检查、规则计算和处理结果发布。
    /// </summary>
    public async Task<DataProcessingResult> ProcessAsync(
        CollectedData data,
        CancellationToken cancellationToken,
        Func<Action, bool> tryCommitSideEffect)
    {
        var startedAt = Stopwatch.GetTimestamp();
        var failed = false;
        try
        {
            var result = await ruleEngine.ExecuteRulesAsync(data, cancellationToken, tryCommitSideEffect);
            if (result.ShouldReject)
            {
                return new DataProcessingResult(
                    DataProcessingDisposition.Rejected,
                    null,
                    result.Quality,
                    result.ErrorMessage);
            }

            return new DataProcessingResult(
                DataProcessingDisposition.Accepted,
                result.Value,
                result.Quality,
                result.ErrorMessage);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            failed = true;
            return new DataProcessingResult(
                DataProcessingDisposition.Failed,
                null,
                DataQuality.Bad,
                $"规则执行失败：{exception.Message}",
                exception);
        }
        finally
        {
            GatewayInstrumentation.RecordProcessing(Stopwatch.GetElapsedTime(startedAt), failed);
        }
    }
}
