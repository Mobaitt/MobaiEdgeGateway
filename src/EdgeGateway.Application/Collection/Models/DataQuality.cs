// 业务说明：本应用模块编排设备采集、数据处理与实时快照的业务流程，集中执行规则校验并通过抽象接口调用运行能力。
namespace EdgeGateway.Application.Collection.Models;

/// <summary>
/// 采集数据质量枚举
/// 参考OPC UA标准质量码定义
/// </summary>
public enum DataQuality
{
    /// <summary>好质量，采集成功且数据可信</summary>
    Good = 0,

    /// <summary>差质量，采集失败或设备离线</summary>
    Bad = 1,

    /// <summary>不确定质量，数据可能不准确</summary>
    Uncertain = 2,

    /// <summary>规则拒绝，采样值未通过校验且不会进入有效快照</summary>
    Rejected = 3
}
