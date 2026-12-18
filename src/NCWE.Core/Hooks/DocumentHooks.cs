// SPDX-License-Identifier: GPL-3.0-only
// Hooks of EditorDocument, ProjectDelta and ChangeSet that the projects above set at startup.
// Each is a public static delegate, null until set; a call through an unset hook does nothing, or answers the
// value it was given. Studio sets them by name.
using System.Collections.Immutable;
using System.Text.Json;

namespace NCWE.Core;

// The volume safeguard: EditorDocument.Execute, the one method every edit command ends in, calls Check first.
// Check throws InvalidDataException to refuse an edit, as Studio's own refusals do, so nothing changes.
public static class DocumentEditGuard
{
	public static Action<EditorDocument, string, ChangeSet, bool>? Check;
}

// Document change events: Editing before a local edit command runs, Edited after an edit command, an undo,
// a redo or an amended placement, External after a collaborator's delta is applied.
public static class DocumentChangeEvents
{
	public static Action<EditorDocument>? Editing;

	public static Action<EditorDocument>? Edited;

	public static Action<EditorDocument, ProjectDelta>? External;

	public static void RaiseEditing(EditorDocument document) => Editing?.Invoke(document);

	public static void RaiseEdited(EditorDocument document) => Edited?.Invoke(document);

	public static void RaiseExternal(EditorDocument document, ProjectDelta delta) => External?.Invoke(document, delta);
}

// The splines kept in the project (ChangeSet.Splines, ProjectDelta.Splines): ProjectDelta.Between adds their
// difference, ApplyTo applies it and Split keeps it in a piece of its own. Unset, each answers Studio's own result.
public static class ProjectSplineHooks
{
	public static Func<ProjectDelta, ProjectData, ProjectData, ProjectDelta>? Between;

	public static Func<ChangeSet, ProjectDelta, ProjectDelta?, ChangeSet>? ApplyTo;

	public static Func<IReadOnlyList<ProjectDelta>, ProjectDelta, IReadOnlyList<ProjectDelta>>? Split;

	public static ProjectDelta AfterBetween(ProjectDelta result, ProjectData before, ProjectData after) => Between is { } hook ? hook(result, before, after) : result;

	public static ChangeSet AfterApplyTo(ChangeSet result, ProjectDelta delta, ProjectDelta? skip) => ApplyTo is { } hook ? hook(result, delta, skip) : result;

	public static IReadOnlyList<ProjectDelta> AfterSplit(IReadOnlyList<ProjectDelta> result, ProjectDelta delta) => Split is { } hook ? hook(result, delta) : result;
}
