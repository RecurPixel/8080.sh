using System.Text;
using System.Xml;
using Eighty80.Application.Options;
using Eighty80.Web.Pages;
using Microsoft.Extensions.Options;

namespace Eighty80.Web.Endpoints;

public static class SeoEndpoints
{
    private static readonly string[] DisallowedPaths =
    [
        "/e/",
        "/feed/",
        "/in/",
        "/api/",
        "/my/",
        "/ops/",
        "/admin/",
        "/login",
        "/signin",
        "/auth/",
        "/_design"
    ];

    public static IEndpointRouteBuilder MapSeoEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/robots.txt", HandleRobots);
        app.MapGet("/sitemap.xml", HandleSitemap);
        return app;
    }

    private static IResult HandleRobots(HttpContext httpContext, IOptions<EditionOptions> editionOptions)
    {
        var baseUrl = editionOptions.Value.ResolvePublicBaseUrl(
            httpContext.Request.Scheme,
            httpContext.Request.Host.ToString());

        var sb = new StringBuilder();
        sb.AppendLine("User-agent: *");
        sb.AppendLine("Allow: /");
        foreach (var path in DisallowedPaths)
        {
            sb.Append("Disallow: ").AppendLine(path);
        }

        sb.Append("Sitemap: ").Append(baseUrl).AppendLine("/sitemap.xml");
        return Results.Text(sb.ToString(), "text/plain; charset=utf-8");
    }

    private static IResult HandleSitemap(HttpContext httpContext, IOptions<EditionOptions> editionOptions)
    {
        var baseUrl = editionOptions.Value.ResolvePublicBaseUrl(
            httpContext.Request.Scheme,
            httpContext.Request.Host.ToString());

        var paths = new List<string>
        {
            "/",
            "/use-cases",
            "/docs"
        };

        foreach (var doc in DocsModel.Sources)
        {
            paths.Add($"/docs/{doc.Key}");
        }

        paths.Add("/status");
        paths.Add("/privacy");
        paths.Add("/terms");

        using var ms = new MemoryStream();
        var settings = new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            Indent = true
        };

        using (var writer = XmlWriter.Create(ms, settings))
        {
            writer.WriteStartDocument();
            writer.WriteStartElement("urlset", "http://www.sitemaps.org/schemas/sitemap/0.9");
            foreach (var p in paths)
            {
                writer.WriteStartElement("url");
                writer.WriteElementString("loc", $"{baseUrl}{p}");
                writer.WriteEndElement();
            }

            writer.WriteEndElement();
            writer.WriteEndDocument();
        }

        return Results.Bytes(ms.ToArray(), "application/xml; charset=utf-8");
    }
}
