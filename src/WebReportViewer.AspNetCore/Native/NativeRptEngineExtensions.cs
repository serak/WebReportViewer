using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using WebReportViewer.Native;

namespace WebReportViewer;

/// <summary>Registers the native .rpt renderer.</summary>
public static class NativeRptEngineExtensions
{
    /// <summary>
    /// Registers <see cref="NativeRptEngine"/> as the report engine, replacing any engine
    /// registered before. Works before or after <c>AddRptViewer</c>.
    /// </summary>
    /// <param name="services">The services.</param>
    /// <param name="configure">Sets how reports connect to their databases, for example another ADO.NET provider.</param>
    public static IServiceCollection AddNativeRptEngine(this IServiceCollection services, Action<NativeRptEngineOptions>? configure = null)
    {
        services.AddOptions<NativeRptEngineOptions>();
        if (configure is not null)
        {
            services.Configure(configure);
        }

        services.RemoveAll<IRptEngine>();
        services.TryAddSingleton<IRptEngine>(provider => new NativeRptEngine(provider.GetRequiredService<IOptions<NativeRptEngineOptions>>().Value));
        return services;
    }
}
