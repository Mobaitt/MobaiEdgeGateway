// 业务说明：使用单调时钟为网关所有关闭阶段共享同一预算，避免各层分别等待造成总关闭时间失控。
using System.Diagnostics;

namespace EdgeGateway.Application.Common.Concurrency;

/// <summary>在多个服务层之间传递同一网关关闭截止时间。</summary>
public sealed class ShutdownDeadline
{
    private readonly TimeSpan _budget;
    private readonly long _startedAt = Stopwatch.GetTimestamp();

    public ShutdownDeadline(TimeSpan budget) => _budget = budget > TimeSpan.Zero ? budget : TimeSpan.Zero;

    /// <summary>读取以单调时钟计算的全局剩余关闭预算。</summary>
    public TimeSpan Remaining
    {
        get
        {
            var remaining = _budget - Stopwatch.GetElapsedTime(_startedAt);
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }
    }

    /// <summary>将本阶段上限裁剪到全局剩余时间，避免子流程突破宿主总预算。</summary>
    public TimeSpan Limit(TimeSpan phaseCap)
    {
        var remaining = Remaining;
        if (phaseCap <= TimeSpan.Zero || remaining <= TimeSpan.Zero)
            return TimeSpan.Zero;
        return remaining < phaseCap ? remaining : phaseCap;
    }
}
