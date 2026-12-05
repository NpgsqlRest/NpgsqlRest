using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NpgsqlRest.Auth;
using NpgsqlRestClient;

namespace NpgsqlRestTests.Setup;

[CollectionDefinition("StaticFilesFallbackTestFixture")]
public class StaticFilesFallbackTestFixtureCollection : ICollectionFixture<StaticFilesFallbackTestFixture> { }

/// <summary>
/// Three applications that serve the same web root with a different StaticFiles:FallbackFilePath:
/// "index.html" (a single-page app, also with StaticFiles:PathHeaders), "protected/app.html" (a fallback file behind AuthorizePaths) and
/// "missing.html" (a fallback file that does not exist).
/// The static settings of the middleware are the same as in StaticFilesTestFixture (they are shared by the process).
/// </summary>
public class StaticFilesFallbackTestFixture : IDisposable
{
    private readonly List<WebApplication> _apps = [];
    private readonly string _webRootPath;

    public string WebRootPath => _webRootPath;

    /// <summary>FallbackFilePath = "index.html"</summary>
    public string SpaAddress { get; }
    /// <summary>FallbackFilePath = "protected/app.html"</summary>
    public string ProtectedAddress { get; }
    /// <summary>FallbackFilePath = "missing.html"</summary>
    public string MissingAddress { get; }

    public const string IndexHtml = "<html><body><div id=\"app\"></div><p>user={user_name}</p></body></html>";
    public const string ProtectedHtml = "<html><body><h1>App for {user_name}</h1></body></html>";
    public const string AppJs = "console.log('app');";

    public StaticFilesFallbackTestFixture()
    {
        _webRootPath = Path.Combine(Path.GetTempPath(), "NpgsqlRestTests", "StaticFilesFallback", Guid.NewGuid().ToString());
        Directory.CreateDirectory(Path.Combine(_webRootPath, "assets"));
        Directory.CreateDirectory(Path.Combine(_webRootPath, "protected"));
        Directory.CreateDirectory(Path.Combine(_webRootPath, "docs"));
        File.WriteAllText(Path.Combine(_webRootPath, "index.html"), IndexHtml);
        File.WriteAllText(Path.Combine(_webRootPath, "assets", "app.js"), AppJs);
        File.WriteAllText(Path.Combine(_webRootPath, "protected", "app.html"), ProtectedHtml);
        File.WriteAllText(Path.Combine(_webRootPath, "login.html"), "<html><body>login</body></html>");

        File.WriteAllText(Path.Combine(_webRootPath, "assets", "override.js"), "1;");
        File.WriteAllText(Path.Combine(_webRootPath, "robots.txt"), "User-agent: *");

        // StaticFiles:PathHeaders of the first application
        SpaAddress = Start("index.html", new StaticFilePathHeaders(
        [
            (["/assets/**"], ["Cache-Control: public, max-age=31536000, immutable"]),
            (["*.js", "*.css"], ["X-Kind: script-or-style"]),
            (["/assets/override.js"], ["Cache-Control: no-cache"]),
            (["*.html"], ["Cache-Control: max-age=60", "X-Page: yes"]),
        ]));
        ProtectedAddress = Start("/protected/app.html");
        MissingAddress = Start("missing.html");
    }

    private string Start(string fallbackFile, StaticFilePathHeaders? pathHeaders = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { WebRootPath = _webRootPath });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(options =>
            {
                options.LoginPath = "/login";
                options.Cookie.Name = "TestAuth";
            });
        builder.Services.AddAuthorization();
        builder.Services.AddAntiforgery(options =>
        {
            options.FormFieldName = "__TestAntiforgeryToken";
            options.HeaderName = "X-Test-Antiforgery";
        });

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseDefaultFiles();

        // the same values as StaticFilesTestFixture
        AppStaticFileMiddleware.ConfigureStaticFileMiddleware(
            parse: true,
            parsePatterns: ["*.html"],
            options: new NpgsqlRestAuthenticationOptions
            {
                DefaultUserIdClaimType = "user_id",
                DefaultNameClaimType = "user_name",
                DefaultRoleClaimType = "user_roles"
            },
            cacheParsedFiles: false,
            antiforgeryFieldNameTag: "antiForgeryFieldName",
            antiforgeryTokenTag: "antiForgeryToken",
            antiforgery: app.Services.GetService<Microsoft.AspNetCore.Antiforgery.IAntiforgery>(),
            headers: ["Cache-Control: no-store, no-cache, must-revalidate", "Pragma: no-cache"],
            authorizePaths: ["/protected/*", "*.secret.html"],
            unauthorizedRedirectPath: "/login.html",
            unautorizedReturnToQueryParameter: "return_to",
            availableClaims: new() { ["user_id"] = null, ["user_name"] = null, ["user_roles"] = null },
            availableEnvVars: null,
            logger: null);

        if (pathHeaders is null)
        {
            // no prefix of the API: every address without a file extension is an address of the application
            app.UseMiddleware<AppStaticFileMiddleware>(new StaticFileFallback(fallbackFile));
        }
        else
        {
            // as the client does it: the endpoints of the API are under /api (NpgsqlRest:UrlPathPrefix)
            app.UseMiddleware<AppStaticFileMiddleware>(new StaticFileFallback(fallbackFile, "/api"), pathHeaders);
        }

        // a middleware that answers a request itself, without an endpoint (as the authentication callbacks do)
        app.Use(async (context, next) =>
        {
            if (context.Request.Path == "/handled-by-middleware")
            {
                context.Response.ContentType = "text/plain";
                await context.Response.WriteAsync("middleware");
                return;
            }
            await next(context);
        });

        app.MapGet("/test-login", async (HttpContext context) =>
        {
            var identity = new ClaimsIdentity([new Claim("user_name", "TestUser")], CookieAuthenticationDefaults.AuthenticationScheme);
            await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));
            await context.Response.WriteAsync("Logged in");
        });
        app.MapGet("/api/hello", () => "hello");
        app.MapPost("/api/post-only", () => "posted");
        app.MapGet("/api/things/{id}", (int id) => Results.NotFound($"thing {id} does not exist"));

        app.StartAsync().GetAwaiter().GetResult();
        _apps.Add(app);
        return app.Urls.First();
    }

#pragma warning disable CA1816
    public void Dispose()
#pragma warning restore CA1816
    {
        foreach (var app in _apps)
        {
            app.StopAsync().GetAwaiter().GetResult();
            app.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        try
        {
            Directory.Delete(_webRootPath, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
