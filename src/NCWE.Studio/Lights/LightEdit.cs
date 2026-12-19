// SPDX-License-Identifier: GPL-3.0-only
// How the light settings write into the project. Every write goes through
// Studio's own document, so it is one undo step, travels to collaborators and saves like Studio's own edits.
// - One light: StudioSession.UpdateSelectedElement (public, 1.0.0). It validates, and turns a selected game
//   light into a project copy that replaces it, as Studio's own Inspector does.
// - Several lights (the table, a look, a handle on a selection): EditorDocument.Execute(name, changes, placeNew: false)
//   (private, Core 1.0.0 EditorDocument:2263) by reflection, one undo step for all, then StudioSession.ElementVersion
//   and _sceneDirty as StudioSession.Apply and UpdateSelectedElement set them. Game lights are left out.
// - During a drag (a slider, a diagram or a 3D handle): LightDraft holds the values; no document changes until the
//   release writes once. Studio's preview reads the draft through LightDraft.PropertiesOf,
//   which UpdatePreviewLights and BuildElementOverlay call.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using NCWE.Core;
using NCWE.Render;
using NCWE.Studio.Session;

namespace NCWE.Studio;

internal static class LightEdit
{
	private const string Part = "lights";


	// The light objects selected: game or project, with their values (a draft if one is being dragged).
	public static IReadOnlyList<ScenePlacement> SelectedLights(StudioSession s)
	{
		var all = (IReadOnlyList<ScenePlacement>)s.SelectedObjects()!;
		return all.Where(p => LightStore.IsLight(p.ElementProperties) && !p.Deleted).ToList();
	}

	public static ScenePlacement? Find(StudioSession s, string id) => MaterialStudio.Document(s).TryGetObject(id);

	// One light: the selected one. Returns false with Studio's error in its status bar when the values are refused.
	public static bool Commit(StudioSession s, ElementProperties props, string name)
	{
		LightDraft.Clear();
		try
		{
			bool done = (bool)s.UpdateSelectedElement(props, name)!;
			if (!done)
			{
				StudioLog.Warn(Part, $"\"{name}\" refused: {s.Error}");
			}
			return done;
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, $"\"{name}\" failed", ex);
			MaterialStudio.SetError(s, ex.Message);
			return false;
		}
	}

	// Several project lights in one undo step. Ids that are not project lights are skipped; the count written returns.
	public static int CommitMany(StudioSession s, IReadOnlyDictionary<string, ElementProperties> byId, string name)
	{
		LightDraft.Clear();
		EditorDocument doc = MaterialStudio.Document(s);
		ChangeSet changes = doc.Project.Changes;
		ImmutableDictionary<string, AuthoredElement> elements = changes.Elements;
		int count = 0;
		foreach (var (id, props) in byId)
		{
			if (!elements.TryGetValue(id, out AuthoredElement? e))
			{
				continue;
			}
			ElementProperties valid;
			try
			{
				valid = props.Validated();
			}
			catch (InvalidDataException ex)
			{
				MaterialStudio.SetError(s, $"{e.Name}: {ex.Message}");
				StudioLog.Warn(Part, $"\"{name}\" refused on {id}: {ex.Message}");
				return 0;
			}
			if (valid != e.Properties)
			{
				elements = elements.SetItem(id, e with { Properties = valid });
				count++;
			}
		}
		if (count == 0)
		{
			return 0;
		}
		try
		{
			doc.Execute(name, changes with { Elements = elements }, false);
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, $"\"{name}\" failed", ex);
			MaterialStudio.SetError(s, ex.Message);
			return 0;
		}
		Touched(s);
		return count;
	}

	// What UpdateSelectedElement and StudioSession.Apply set after a write: the preview and the overlay rebuild.
	private static void Touched(StudioSession s)
	{
		s.ElementVersion++;
		s._sceneDirty = true;
		MaterialStudio.SetError(s, "");
	}

	public static void Status(StudioSession s, string text) => MaterialStudio.SetStatus(s, text);
}

// The values of lights being dragged, by element id. Studio's preview and overlay read them through
// PropertiesOf, so the view follows a drag before it is written.
public static class LightDraft
{
	private static readonly ConcurrentDictionary<string, ElementProperties> Drafts = new(StringComparer.Ordinal);

	// Changes with each draft step, so the preview's project-light feed knows to rebuild.
	public static long Version { get; private set; }

	public static bool Active => !Drafts.IsEmpty;

	internal static void Set(string id, ElementProperties props)
	{
		Drafts[id] = props;
		Version++;
		D3DRenderer.Touch();
	}

	internal static ElementProperties? Of(string id) => Drafts.TryGetValue(id, out ElementProperties? p) ? p : null;

	internal static void Clear()
	{
		if (!Drafts.IsEmpty)
		{
			Drafts.Clear();
			Version++;
			D3DRenderer.Touch();
		}
	}

	// StudioSession.UpdatePreviewLights reads an element's properties here.
	public static ElementProperties PropertiesOf(AuthoredElement element) =>
		!Drafts.IsEmpty && Drafts.TryGetValue(element.Id, out ElementProperties? p) ? p : element.Properties;

	// StudioSession.BuildElementOverlay reads a placement's properties here.
	public static ElementProperties? PropertiesOf(ScenePlacement placement) =>
		!Drafts.IsEmpty && Drafts.TryGetValue(placement.Id, out ElementProperties? p) ? p : placement.ElementProperties;
}
