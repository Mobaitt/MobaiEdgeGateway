// 业务说明：本通信适配模块负责驱动插件的发现、隔离加载与运行的协议交互，把设备或目标端的数据格式转换为网关统一契约。
using System.Reflection;
using System.Runtime.Loader;
using EdgeGateway.DriverSdk;

namespace EdgeGateway.Infrastructure.Communication.Drivers.Plugins;

/// <summary>
/// 负责驱动插件发现、隔离加载和运行相关能力，并保持网关内部接口和领域语义一致。
/// Resolves plugin-private dependencies while sharing the host's DriverSdk contract assembly.
/// This load context is not a security sandbox and is intentionally kept alive for the process lifetime.
/// </summary>
internal sealed class DriverPluginLoadContext : AssemblyLoadContext
{
    private readonly AssemblyDependencyResolver _resolver;
    private readonly string _sdkAssemblyName = typeof(IDriverFactory).Assembly.GetName().Name!;

    public DriverPluginLoadContext(string entryAssemblyPath)
        : base($"driver-plugin:{Path.GetFileNameWithoutExtension(entryAssemblyPath)}", isCollectible: false)
    {
        _resolver = new AssemblyDependencyResolver(entryAssemblyPath);
    }

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        if (string.Equals(assemblyName.Name, _sdkAssemblyName, StringComparison.OrdinalIgnoreCase))
            return null;

        var path = _resolver.ResolveAssemblyToPath(assemblyName);
        return path is null ? null : LoadFromAssemblyPath(path);
    }

    protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
    {
        var path = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
        return path is null ? IntPtr.Zero : LoadUnmanagedDllFromPath(path);
    }
}
