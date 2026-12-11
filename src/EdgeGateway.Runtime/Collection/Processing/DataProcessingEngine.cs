using EdgeGateway.Application.Abstractions.Rules;
using EdgeGateway.Application.Collection.Models;

namespace EdgeGateway.Runtime.Collection.Processing;

/// <summary>Applies configured rules and returns an explicit outcome for each sampled value.</summary>
internal sealed class DataProcessingEngine(IRuleEngine ruleEngine)
{
    public async Task<DataProcessingResult> ProcessAsync(CollectedData data, CancellationToken cancellationToken)
    {
        try
        {
            var result = await ruleEngine.ExecuteRulesAsync(data, cancellationToken);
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
            return new DataProcessingResult(
                DataProcessingDisposition.Failed,
                null,
                DataQuality.Bad,
                $"规则执行失败：{exception.Message}",
                exception);
        }
    }
}
