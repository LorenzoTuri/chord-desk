using Microsoft.Extensions.DependencyInjection.Extensions;
#if WINDOWS
using ChordDesk.App.Native.Windows;
#elif ANDROID
using ChordDesk.App.Native.Android;
#endif

namespace ChordDesk.App.Native;

/// <summary>DI entry point for the native workspace.</summary>
public static class NativeWorkspaceExtensions
{
    /// <summary>Registers the platform workspace.</summary>
    public static IServiceCollection AddNativeWorkspace(this IServiceCollection services)
    {
        services.TryAddSingleton<NativeWorkspaceFeatures>();
#if WINDOWS
        services.TryAddSingleton<INativeWorkspace, WindowsWorkspace>();
#elif ANDROID
        services.TryAddSingleton<INativeWorkspace, AndroidWorkspace>();
#endif
        return services;
    }
}
