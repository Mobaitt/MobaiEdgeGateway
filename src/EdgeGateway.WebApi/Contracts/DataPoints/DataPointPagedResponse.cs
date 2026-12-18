using EdgeGateway.WebApi.Contracts.Common;

namespace EdgeGateway.WebApi.Contracts.DataPoints;

/// <summary>点位分页响应，同时汇总当前筛选结果中的启用数量。</summary>
public sealed class DataPointPagedResponse : PagedResponse<DataPointResponse>
{
    /// <summary>当前筛选范围内已启用的数据点数量。</summary>
    public int EnabledTotal { get; set; }
}
