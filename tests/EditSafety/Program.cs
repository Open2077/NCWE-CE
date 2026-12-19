// SPDX-License-Identifier: GPL-3.0-only
using System.Net;
using System.Net.Http.Json;
using NCWE.Collab;
using NCWE.Collab.Client;
using NCWE.Core;
using NCWE.Studio;

int passed = 0;
void Check(bool condition, string name)
{
    if (!condition) throw new Exception(name);
    Console.WriteLine($"PASS {name}");
    passed++;
}

var safety = new EditSafety();
var doc = new EditorDocument(ProjectData.Create("World"));
var copy = new EditorDocument(doc.Project);
Check(safety.Warning(doc, LiveState.Live) is null, "connected");
Check(safety.Warning(doc, LiveState.Reconnecting) == LiveState.Reconnecting, "connection lost");
Check(safety.Warning(doc, LiveState.Live) is null, "reconnected");
Check(safety.Warning(doc, null) is null, "intentional leave");
safety.Disconnected(doc);
Check(safety.Warning(doc, null) == LiveState.Ended, "unexpected end");
Check(safety.Warning(copy, null) is null && safety.Warning(doc, null) is null, "document cleanup");
safety.Disconnected(doc);
Check(safety.Warning(doc, LiveState.Connecting) is null && safety.Warning(doc, null) is null, "new session cleanup");

Check(EditSafety.SnapshotCoversEdits(LiveState.Live, 0, 5, 5), "saved snapshot");
Check(!EditSafety.SnapshotCoversEdits(LiveState.Live, 1, 5, 5), "pending edits stay dirty");
Check(!EditSafety.SnapshotCoversEdits(LiveState.Reconnecting, 0, 5, 5), "offline edits stay dirty");
Check(!EditSafety.SnapshotCoversEdits(LiveState.Live, 0, 6, 5), "later edits stay dirty");

var target = Guid.NewGuid();
var server = new ProjectHandler(new(target, "World", null, default, default, 3, 3, 0));
using var http = new HttpClient(server);
using var client = new CollabClient(new Uri("https://example.invalid"), "", http);
safety.Remember(doc, "account/world", target, 3);
Task<SaveChoice> Save(EditorDocument document, SaveRisk expected, SaveChoice answer, string key = "account/world")
    => safety.CheckAsync(client, document, key, server.Project.Id, (risk, _) =>
        risk == expected ? Task.FromResult(answer) : throw new Exception($"Unexpected risk {risk}"));

Check(await Save(doc, SaveRisk.None, SaveChoice.Cancel) == SaveChoice.Upload, "current version");
Check(await Save(copy, SaveRisk.Unknown, SaveChoice.Cancel) == SaveChoice.Cancel, "same ID in another file");
Check(await Save(doc, SaveRisk.Unknown, SaveChoice.Cancel, "other/world") == SaveChoice.Cancel, "different account");
server.Project = server.Project with { Id = Guid.NewGuid() };
Check(await Save(doc, SaveRisk.Unknown, SaveChoice.Cancel) == SaveChoice.Cancel, "different cloud target");
server.Project = server.Project with { Id = target, LatestVersion = 4 };
Check(await Save(doc, SaveRisk.Stale, SaveChoice.Cancel) == SaveChoice.Cancel, "cancel stale save");
Check(await Save(doc, SaveRisk.Stale, SaveChoice.Local) == SaveChoice.Local, "save file instead");
Check(await safety.CheckAsync(client, doc, "account/world", target, null) == SaveChoice.Cancel, "unattended stale save");
Check(await Save(doc, SaveRisk.Stale, SaveChoice.Upload) == SaveChoice.Upload, "explicit new version");
server.Project = server.Project with { Live = new("", new(Guid.NewGuid(), "Editor"), default, 1) };
Check(await Save(doc, SaveRisk.Live, SaveChoice.Upload) == SaveChoice.Cancel, "active shared world");
server.Status = HttpStatusCode.NotFound;
Check(await Save(doc, SaveRisk.None, SaveChoice.Cancel) == SaveChoice.Create, "deleted project fallback");
server.Status = HttpStatusCode.ServiceUnavailable;
try { await Save(doc, SaveRisk.None, SaveChoice.Upload); throw new Exception("Failed lookup allowed save"); }
catch (CollabApiException ex) { Check(ex.Status == 503, "failed lookup stops save"); }
Console.WriteLine($"{passed} passed");

sealed class ProjectHandler(CloudProjectInfo project) : HttpMessageHandler
{
    public CloudProjectInfo Project = project;
    public HttpStatusCode Status = HttpStatusCode.OK;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Method != HttpMethod.Get || request.RequestUri?.AbsolutePath != $"/v1/projects/{Project.Id}")
            throw new Exception("Unexpected request");
        return Task.FromResult(new HttpResponseMessage(Status)
        {
            Content = Status == HttpStatusCode.OK ? JsonContent.Create(new ProjectDetailsResponse(Project, [])) : new StringContent("{}")
        });
    }
}
