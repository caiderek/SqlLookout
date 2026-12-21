using Microsoft.AspNetCore.Http;

namespace SqlLookout.Web;

/// <summary>
/// Finds out whether the browser itself is on http or https. Behind a reverse proxy the program only knows what the
/// proxy's X-Forwarded-Proto claims, and that can be missing or wrong (it is a fixed text in the IIS rule). Believing a
/// wrong "https" made sign-in impossible: the browser throws away a Secure cookie on an http page, so every form failed.
/// </summary>
internal static class BrowserScheme
{
    /// <summary>
    /// A form post carries the page's own address (Origin, or Referer in older browsers). For other requests, the
    /// sign-in cookie tells: a __Host- cookie only ever comes from an https page.
    /// </summary>
    internal static Task Use(HttpContext ctx, RequestDelegate next)
    {
        var request = ctx.Request;
        if (HttpMethods.IsPost(request.Method))
            request.Scheme = SchemeOf(request.Headers.Origin) ?? SchemeOf(request.Headers.Referer) ?? request.Scheme;
        else if (request.Cookies.ContainsKey(SignInCookie.HttpsName)) request.Scheme = Uri.UriSchemeHttps;
        else if (request.Cookies.ContainsKey(SignInCookie.HttpName)) request.Scheme = Uri.UriSchemeHttp;
        return next(ctx);
    }

    private static string? SchemeOf(string? address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) ? uri.Scheme : null;
}

/// <summary>
/// The sign-in cookie, with one name on https (where it is Secure) and another on http. Browsers share cookies between all
/// ports of a host and never let an http page replace a Secure cookie, so one name for both would block sign-in over http.
/// </summary>
internal sealed class SignInCookie : CookieBuilder
{
    internal const string HttpsName = "__Host-sqllookout.auth";
    internal const string HttpName = "sqllookout-http.auth";

    // AddServices registers the accessor; the storage behind it is shared by all instances.
    private static readonly HttpContextAccessor Accessor = new();

    public SignInCookie()
    {
        HttpOnly = true;
        SecurePolicy = CookieSecurePolicy.SameAsRequest;
        SameSite = SameSiteMode.Strict;
        Path = "/"; // required by the __Host- prefix
        IsEssential = true;
    }

    public override string? Name
    {
        get => Accessor.HttpContext?.Request.IsHttps ?? true ? HttpsName : HttpName;
        set => throw new NotSupportedException("The name follows the connection.");
    }
}
