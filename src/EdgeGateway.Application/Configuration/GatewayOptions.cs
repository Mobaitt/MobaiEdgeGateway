// 业务说明：集中绑定网关身份、采集、发送、可靠队列、规则、数据库和演示模式参数，供宿主启动时校验并注入业务服务。
namespace EdgeGateway.Application.Configuration;

/// <summary>
/// 网关配置选项
/// </summary>
public class GatewayOptions
{
    /// <summary>网关实例身份；部署多个实例时必须为每个实例配置唯一 ID。</summary>
    public GatewayIdentityOptions Identity { get; set; } = new();

    /// <summary>
    /// 采集配置
    /// </summary>
    public CollectionOptions Collection { get; set; } = new();

    /// <summary>
    /// 发送配置
    /// </summary>
    public SendOptions Send { get; set; } = new();

    /// <summary>持久化遥测队列配置。</summary>
    public ReliableQueueOptions ReliableQueue { get; set; } = new();

    /// <summary>
    /// 规则引擎配置
    /// </summary>
    public RulesOptions Rules { get; set; } = new();

    /// <summary>
    /// 数据库配置
    /// </summary>
    public DatabaseOptions Database { get; set; } = new();

    /// <summary>
    /// 演示模式配置
    /// </summary>
    public DemoModeOptions DemoMode { get; set; } = new();

    /// <summary>网关关停总时限；全部阶段共享同一个单调时钟预算。</summary>
    public ShutdownOptions Shutdown { get; set; } = new();
}

/// <summary>限制网关从关闭屏障建立到发送资源清理的总等待时间。</summary>
public sealed class ShutdownOptions
{
    /// <summary>关停总预算秒数，默认 120 秒；部署宿主应配置更长的外层停止宽限。</summary>
    public int TotalTimeoutSeconds { get; set; } = 120;
}

/// <summary>单个边缘网关实例的稳定标识。</summary>
public class GatewayIdentityOptions
{
    /// <summary>该实例的唯一标识，兼容默认值以维持旧 MQTT payload 行为。</summary>
    public string Id { get; set; } = "edge-gateway-001";

    /// <summary>运维展示名称。</summary>
    public string Name { get; set; } = "Mobai Edge Gateway";
}

/// <summary>
/// 采集配置选项
/// </summary>
public class CollectionOptions
{
    /// <summary>单次连接、读取和写入的通信超时。</summary>
    public int CommunicationTimeoutMs { get; set; } = 5000;
    /// <summary>
    /// 数据聚合窗口间隔（毫秒）
    /// 默认值：1000ms（1 秒）
    /// 说明：采集数据后在此时间窗口内聚合，然后批量推送给发送服务
    /// </summary>
    public int AggregateWindowMs { get; set; } = 1000;

    /// <summary>
    /// 数据过期时间（秒）
    /// 默认值：30 秒
    /// 说明：超过此时间未更新的数据标记为 Bad，清空用于展示和下发的值
    /// </summary>
    public int DataExpirationSeconds { get; set; } = 30;

    /// <summary>
    /// 默认采集周期（毫秒）
    /// 默认值：1000ms（1 秒）
    /// 说明：新建设备时的默认采集间隔
    /// </summary>
    public int DefaultPollingIntervalMs { get; set; } = 1000;

    /// <summary>
    /// 最小采集周期（毫秒）
    /// 默认值：100ms
    /// 说明：防止采集过频影响系统性能
    /// </summary>
    public int MinPollingIntervalMs { get; set; } = 100;

    /// <summary>
    /// 最大采集周期（毫秒）
    /// 默认值：60000ms（60 秒）
    /// 说明：防止采集间隔过长导致数据不及时
    /// </summary>
    public int MaxPollingIntervalMs { get; set; } = 60000;

    /// <summary>每台设备保留的最近处理失败摘要条数，限制诊断内存占用。</summary>
    public int RecentProcessingFailureCapacity { get; set; } = 100;

    /// <summary>单条处理失败摘要的消息字符上限，避免异常文本携带大对象内容。</summary>
    public int ProcessingFailureMessageLimit { get; set; } = 512;
}

/// <summary>
/// 发送配置选项
/// </summary>
public class SendOptions
{
    /// <summary>
    /// 通道配置缓存过期时间（秒）
    /// 默认值：30 秒
    /// 说明：通道配置缓存在此时间后自动刷新
    /// </summary>
    public int ChannelCacheExpirationSeconds { get; set; } = 30;

    /// <summary>
    /// HTTP 发送超时时间（毫秒）
    /// 默认值：5000ms（5 秒）
    /// 说明：HTTP 请求超过此时间未响应则超时
    /// </summary>
    public int HttpTimeoutMs { get; set; } = 5000;

    /// <summary>
    /// MQTT QoS 级别
    /// 默认值：1（至少一次）
    /// 说明：0=至多一次，1=至少一次，2=恰好一次
    /// </summary>
    public int MqttQoS { get; set; } = 1;

    /// <summary>
    /// 最大并发发送通道数
    /// 默认值：10
    /// 说明：限制并发发送数量，防止并发过高影响性能
    /// </summary>
    public int MaxConcurrentChannels { get; set; } = 10;

    /// <summary>发送 Worker 等待全局并发许可的最长时间；超时不领取可靠消息租约。</summary>
    public int PermitWaitTimeoutMs { get; set; } = 5000;

    /// <summary>发送超时后等待驱动实际退出的宽限期；超出后保留许可并隔离通道。</summary>
    public int DriverExitGraceMs { get; set; } = 2000;

    /// <summary>网关发布可靠路由后，等待快速通道启动的预算；超时后慢连接继续在受监管后台重试。</summary>
    public int StartupChannelInitializationBudgetMs { get; set; } = 5000;
}

/// <summary>独立 SQLite 可靠消息队列配置。</summary>
public class ReliableQueueOptions
{
    private long _maxStorageBytes = 512L * 1024 * 1024;

    /// <summary>SQLite 队列数据库、WAL、索引和消息负载的磁盘占用上限。</summary>
    public long MaxStorageBytes { get => _maxStorageBytes; set => _maxStorageBytes = value; }

    /// <summary>兼容旧配置名；新配置请使用 MaxStorageBytes。</summary>
    public long MaxPayloadBytes { get => _maxStorageBytes; set => _maxStorageBytes = value; }

    /// <summary>待发送消息有效期。</summary>
    public int MessageTtlHours { get; set; } = 24;

    /// <summary>在途消息租约时长；进程崩溃后超过此时间可重新领取。</summary>
    public int LeaseSeconds { get; set; } = 60;

    /// <summary>死信及已完成消息保留天数。</summary>
    public int TerminalRetentionDays { get; set; } = 7;

    /// <summary>队列轮询间隔。</summary>
    public int PollIntervalMs { get; set; } = 500;

    /// <summary>过期消息清理间隔。</summary>
    public int MaintenanceIntervalMinutes { get; set; } = 5;

    /// <summary>WAL checkpoint 间隔。</summary>
    public int CheckpointIntervalMinutes { get; set; } = 60;

    /// <summary>单进程内等待可靠队列写入闸门的最长时间，超时后拒绝当前操作。</summary>
    public int WriteLockWaitTimeoutMs { get; set; } = 5000;

    /// <summary>SQLite 因其他连接占用数据库时的写锁等待上限；驱动命令超时按整秒向上取整。</summary>
    public int SqliteBusyTimeoutMs { get; set; } = 5000;

    /// <summary>为系统日志和其他网关数据预留的最低磁盘空间；低于此余量时拒收新可靠消息。</summary>
    public long MinimumFreeSpaceBytes { get; set; } = 16L * 1024 * 1024;

    /// <summary>指数退避起始毫秒。</summary>
    public int RetryBaseDelayMs { get; set; } = 1000;

    /// <summary>指数退避最大毫秒。</summary>
    public int RetryMaxDelayMs { get; set; } = 60000;
}

/// <summary>
/// 规则引擎配置选项
/// </summary>
public class RulesOptions
{
    /// <summary>
    /// 规则缓存过期时间（分钟）
    /// 默认值：5 分钟
    /// 说明：规则缓存在此时间后自动从数据库重新加载
    /// </summary>
    public int CacheExpirationMinutes { get; set; } = 5;
}

/// <summary>
/// </summary>

/// <summary>
/// 数据库配置选项
/// </summary>
public class DatabaseOptions
{
    /// <summary>
    /// 数据库类型
    /// 默认值：SQLite
    /// 说明：目前仅支持 SQLite
    /// </summary>
    public string Type { get; set; } = "SQLite";

    /// <summary>
    /// 数据库连接字符串
    /// 默认值：Data Source=gateway.db
    /// </summary>
    public string ConnectionString { get; set; } = "Data Source=gateway.db";

    /// <summary>配置库每条 SQLite 命令等待外部写锁的秒数，EF 命令超时与驱动忙等待保持一致。</summary>
    public int BusyTimeoutSeconds { get; set; } = 5;

    /// <summary>
    /// 是否启用敏感数据日志
    /// 默认值：false
    /// 说明：生产环境建议关闭，避免泄露敏感信息
    /// </summary>
    public bool EnableSensitiveDataLogging { get; set; } = false;
}

/// <summary>
/// 演示模式配置选项
/// </summary>
public class DemoModeOptions
{
    /// <summary>
    /// 是否启用演示模式
    /// 默认值：false
    /// 说明：启用后，所有修改操作（增删改）将被禁止，只能查询
    /// </summary>
    public bool Enabled { get; set; } = false;

    /// <summary>
    /// 演示模式提示消息
    /// 默认值：演示模式下不允许修改数据
    /// </summary>
    public string Message { get; set; } = "演示模式下不允许修改数据，仅支持查询操作";
}
