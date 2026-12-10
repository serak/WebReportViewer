using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using WebReportViewer;
using WebReportViewer.Engine;
using WebReportViewer.Viewer;

namespace Microsoft.Extensions.DependencyInjection
{
    /// <summary>Registers the report viewer services.</summary>
    public static class RptViewerServiceCollectionExtensions
    {
        /// <summary>
        /// Registers the report engine. Called for you by <see cref="AddRptViewer"/> and
        /// <see cref="AddRptEngineHost"/>; call it yourself to change how reports are rendered, for
        /// example to point a site running on Linux at a render node.
        /// </summary>
        public static IServiceCollection AddRptEngine(this IServiceCollection services, Action<RptEngineOptions>? configure = null)
        {
            services.AddOptions<RptEngineOptions>();
            if (configure is not null)
            {
                services.Configure(configure);
            }

            services.AddHttpClient();
            services.TryAddSingleton<IRptEngine>(provider =>
                provider.GetRequiredService<IOptions<RptEngineOptions>>().Value.RemoteUrl is null
                    ? ActivatorUtilities.CreateInstance<LocalRptEngine>(provider)
                    : ActivatorUtilities.CreateInstance<RemoteRptEngine>(provider));
            return services;
        }

        /// <summary>Registers the services behind <c>MapRptViewer</c>.</summary>
        public static IServiceCollection AddRptViewer(this IServiceCollection services, Action<RptViewerOptions>? configure = null)
        {
            services.AddOptions<RptViewerOptions>();
            if (configure is not null)
            {
                services.Configure(configure);
            }

            services.AddRptEngine();
            services.TryAddSingleton<ReportLocator>();
            services.TryAddSingleton<DocumentStore>();
            services.TryAddSingleton<RptViewerService>();
            return services;
        }

        /// <summary>
        /// Registers the services behind <c>MapRptEngineHost</c>, which turns a Windows app into a
        /// render node for sites that run elsewhere.
        /// </summary>
        public static IServiceCollection AddRptEngineHost(this IServiceCollection services, Action<RptEngineHostOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(configure);
            services.Configure(configure);
            services.AddRptEngine();
            return services;
        }
    }
}

namespace Microsoft.AspNetCore.Builder
{
    /// <summary>Maps the report viewer endpoints.</summary>
    public static class RptViewerEndpointRouteBuilderExtensions
    {
        /// <summary>
        /// Maps the endpoints used by the <c>&lt;rpt-viewer&gt;</c> browser component, and the component
        /// itself at <c>{pattern}/assets/rpt-viewer.js</c>. Chain <c>RequireAuthorization()</c> on the
        /// result to restrict who can view reports; the component's script files stay public.
        /// </summary>
        public static RouteGroupBuilder MapRptViewer(this IEndpointRouteBuilder endpoints, [StringSyntax("Route")] string pattern = "/rpt-viewer")
        {
            ArgumentNullException.ThrowIfNull(endpoints);
            var registered = endpoints.ServiceProvider.GetService<IServiceProviderIsService>();
            if (registered is not null && !registered.IsService(typeof(RptViewerService)))
            {
                throw new InvalidOperationException("Call builder.Services.AddRptViewer() before MapRptViewer().");
            }

            RouteGroupBuilder group = endpoints.MapGroup(pattern);

            // The scripts hold no report data and are fetched by <script> tags, which cannot send an
            // Authorization header. Keep them reachable when the group requires authorization.
            group.MapGet("/assets/{**path}", (HttpContext http, string path) => EmbeddedAssets.ServeAsync(http, path))
                .AllowAnonymous();
            group.MapGet("/info", (HttpContext http, RptViewerService viewer, string? report) => viewer.InfoAsync(http, report));
            group.MapPost("/render", (HttpContext http, RptViewerService viewer) => viewer.RenderAsync(http));
            group.MapGet("/documents/{id}/pdf", (HttpContext http, RptViewerService viewer, string id) => viewer.Pdf(http, id));
            group.MapGet("/documents/{id}/export/{format}", (HttpContext http, RptViewerService viewer, string id, string format) => viewer.ExportAsync(http, id, format));

            return group;
        }

        /// <summary>
        /// Maps the render node endpoints. Run this on a Windows machine that has the SAP Crystal
        /// Reports runtime, and point other sites at it with <see cref="RptEngineOptions.RemoteUrl"/>.
        /// </summary>
        public static RouteGroupBuilder MapRptEngineHost(this IEndpointRouteBuilder endpoints, [StringSyntax("Route")] string pattern = "/rpt-engine")
        {
            ArgumentNullException.ThrowIfNull(endpoints);
            return EngineHostEndpoints.Map(endpoints, pattern);
        }
    }
}
