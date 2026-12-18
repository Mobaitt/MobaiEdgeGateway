// 业务说明：把 SQLite 在配置库各持久化入口抛出的锁、约束和存储故障转换成稳定业务错误。
using EdgeGateway.Application.Exceptions;
using Microsoft.Data.Sqlite;

namespace EdgeGateway.Infrastructure.Persistence.Sqlite;

/// <summary>分类原始 SQLite 异常及 EF Core 包装异常，不把所有数据库故障都当成忙锁。</summary>
public static class SqliteFailureClassifier
{
    /// <summary>判断异常链中是否包含 SQLite 驱动错误。</summary>
    public static bool ContainsSqliteFailure(Exception exception) => FindSqliteException(exception) is not null;

    /// <summary>按 SQLite 主码和扩展码映射到配置冲突、忙锁或独立存储故障。</summary>
    public static Exception Translate(Exception exception)
    {
        var sqlite = FindSqliteException(exception);
        if (sqlite is null)
            return exception;

        if (sqlite.SqliteExtendedErrorCode is 1555 or 2067)
            return new GatewayConflictException("数据库记录与现有编码冲突，请刷新后重试。", exception);
        if (sqlite.SqliteExtendedErrorCode == 787)
            return new GatewayConflictException("关联记录已删除或仍被引用，请刷新后重试。", exception);
        if (sqlite.SqliteErrorCode is 5 or 6)
            return new GatewayStorageBusyException("配置数据库暂时被占用，请稍后重试保存。", exception);
        if (sqlite.SqliteErrorCode == 13)
            return new GatewayStorageFailureException("配置数据库磁盘空间不足，当前操作未能保存。", "DATABASE_DISK_FULL", exception);
        if (sqlite.SqliteErrorCode is 10 or 11 or 14 or 26)
            return new GatewayStorageFailureException("配置数据库暂时无法读取或写入，请检查磁盘和数据库文件。", "DATABASE_IO_ERROR", exception);
        return exception;
    }

    private static SqliteException? FindSqliteException(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
            if (current is SqliteException sqlite)
                return sqlite;
        return null;
    }
}
