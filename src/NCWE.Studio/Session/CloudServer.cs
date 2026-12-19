// SPDX-License-Identifier: GPL-3.0-only
using System.Net;
using NCWE.Collab;

namespace NCWE.Studio.Session;

internal static class CloudServer
{
    public static Uri Resolve(string? environment, string? saved) =>
        Parse(environment) ?? Parse(saved) ?? new Uri(CollabProtocol.DefaultService);

    public static Uri? Parse(string? value)
    {
        var text = value?.Trim();
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || !uri.IsWellFormedOriginalString()
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            return null;

        // Uri canonicalizes "loopback" to localhost and drops an empty user name.
        var authority = text!.Split('/', 4)[2];
        if (authority.Contains('@') || authority.Split(':')[0].Equals("loopback", StringComparison.OrdinalIgnoreCase))
            return null;

        // Only literal loopback addresses and localhost may use cleartext HTTP.
        if (uri.Scheme == Uri.UriSchemeHttp && !IsLocal(uri))
            return null;

        return new Uri(uri.AbsoluteUri.TrimEnd('/') + "/");
    }

    public static bool IsLocal(Uri uri) =>
        uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || (IPAddress.TryParse(uri.IdnHost, out var address) && IPAddress.IsLoopback(address));

    // Preserve existing links on the official service. A different port or path can be a separate server.
    public static bool MatchesService(Uri service, string key) =>
        service.AbsoluteUri == CollabProtocol.DefaultService ? !key.Contains('#')
            : key.StartsWith(service.AbsoluteUri + "#", StringComparison.Ordinal);

    public static string ProjectKey(Uri service, Guid account, Guid project) =>
        (service.AbsoluteUri == CollabProtocol.DefaultService ? "" : service.AbsoluteUri + "#") + $"{account:N}/{project:N}";
}
