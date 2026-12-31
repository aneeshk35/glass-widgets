using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using GlassWidgets.Features.School;
using GlassWidgets.Windows.Features.Accounts;
using Microsoft.Web.WebView2.Core;

namespace GlassWidgets.Windows.Features.School;

/// <summary>The app's own sign-in window, for school: one profile of its own, which Home Access and Google Classroom share.</summary>
internal sealed class SchoolWindow : ISchoolSignIn
{
    private const string Profile = "school";
    private string? _agent;

    public static string MissingText => WebSignIn.MissingText;
    public static string? DownloadPage => WebSignIn.DownloadPage;

    public bool Available => WebSignIn.Installed;

    /// <summary>The name Edge gives itself in that window, so a check looks like the browser that signed in, which it is.</summary>
    public string Agent => _agent ??= Name(CoreWebView2Environment.GetAvailableBrowserVersionString());

    private static string Name(string version)
    {
        var major = version.Split('.')[0];
        return $"Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/{major}.0.0.0 Safari/537.36 Edg/{major}.0.0.0";
    }

    public Task<bool> SignIn(string startUrl, string site, string title, string note, Func<IReadOnlyDictionary<string, string>, bool> done) => WebSignIn.SignIn(Profile, startUrl, title, done, site, note);
    public Task<Dictionary<string, string>> Cookies(string url) => WebSignIn.Cookies(Profile, url);
    public Task<bool> SignOut() => WebSignIn.SignOut(Profile);
}
