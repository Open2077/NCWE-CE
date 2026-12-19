// SPDX-License-Identifier: GPL-3.0-only
using NCWE.Collab;
using NCWE.Studio.Session;

int passed = 0;
void Check(bool condition, string name)
{
    if (!condition) throw new Exception(name);
    passed++;
}

foreach (var invalid in new[] {
    "", " ", "/relative", "ftp://example.org", "http://example.org", "http://localhost.example.org",
    "http://loopback", "http://192.168.0.1", "http://[::2]", "https://user@example.org",
    "https://user:pass@example.org", "https://@example.org", "https://example.org/?",
    "https://example.org/?q=1", "https://example.org/#", "https://example.org/#section",
    "https://example.org\\bad", "https://example.org:99999" })
    Check(CloudServer.Parse(invalid) is null, invalid);

foreach (var valid in new[] { "http://localhost:8080/", "http://127.0.0.1/", "http://[::1]/", "https://example.org/base/" })
    Check(CloudServer.Parse(valid)?.AbsoluteUri == valid, valid);

const string saved = "https://example.org:8443/api/";
const string environment = "https://override.example.org/";
const string unsafeUrl = "http://example.org";
Check(CloudServer.Parse("  https://EXAMPLE.org:8443/api/// ")?.AbsoluteUri == saved, "normalize");
Check(CloudServer.Resolve(environment, saved).AbsoluteUri == environment, "override");
Check(CloudServer.Resolve(null, saved).AbsoluteUri == saved, "saved");
Check(CloudServer.Resolve(unsafeUrl, saved).AbsoluteUri == saved, "invalid override");
Check(CloudServer.Resolve(null, unsafeUrl).AbsoluteUri == CollabProtocol.DefaultService, "invalid setting");
Check(CloudServer.Resolve(null, null).AbsoluteUri == CollabProtocol.DefaultService, "reset");

var account = Guid.NewGuid();
var project = Guid.NewGuid();
string Key(string url) => CloudServer.ProjectKey(new Uri(url), account, project);
Check(Key(CollabProtocol.DefaultService) == $"{account:N}/{project:N}", "existing links");
Check(Key(saved) != Key("https://example.org/api/"), "different ports");
Check(Key(saved) != Key("https://example.org:8443/"), "different paths");
Check(CloudServer.MatchesService(new Uri(saved), Key(saved)), "same service");
Check(!CloudServer.MatchesService(new Uri(CollabProtocol.DefaultService), Key(saved)), "keep custom links");
Check(!CloudServer.MatchesService(new Uri(saved), Key(CollabProtocol.DefaultService)), "keep official links");
Check(!CloudServer.MatchesService(new Uri("https://example.org:8443/"), Key(saved)), "keep nested service links");
Console.WriteLine($"{passed} checks passed.");
