// SPDX-License-Identifier: GPL-3.0-only
// The Inspector's row for the texture scale of stretched meshes.
// Under the Scale row of the Transform panel, for the selected project meshes (Added objects with a mesh, the ones the
// restores the original UVs. The state and the changes go through TextureScaleModes.cs (Stretches, Handle):
// one request is one undo step for all the selected objects. Several objects in both modes show no choice lit.
// Refreshed from SpaceMode.AfterShow (Studio's ShowTransform) only when the selection or the document changed.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NCWE.Core;
using NCWE.Render;
using NCWE.Studio.Session;

namespace NCWE.Studio;

internal static class TextureScaleRow
{
	private const string Part = "texture-scale-row";
	private static StackPanel? _row;

	private static Segments? _modes;

	private static StudioSession? _session;

	private static List<string> _ids = new();

	private static (long Selection, long Revision) _shownFor = (-1, -1);

	internal static void Attach(MainWindow window)
	{
		if (window.TransformEditor is not Panel editor)
		{
			StudioLog.Warn(Part, "MainWindow.TransformEditor not found: no texture-scale row");
			return;
		}
		_modes = new Segments(new[] { "keep", "stretch" }, mode => Send(mode),
			v => v == "keep" ? L.T("Texture: keep scale") : L.T("Texture: stretch with the object"));
		var restore = new Button { Content = L.T("Restore original UVs"), FontSize = 12, Padding = new Thickness(9, 3, 9, 4) };
		restore.Click += (_, _) => Send("restore");
		_row = new StackPanel { Spacing = 4, Margin = new Thickness(0, 6, 0, 0), Visibility = Visibility.Collapsed, Children = { _modes.Panel, restore } };
		editor.Children.Add(_row);
		StudioLog.Info(Part, "texture-scale row under the Transform panel's Scale");
	}

	// From SpaceMode.AfterShow, at each return of ShowTransform.
	internal static void Show(StudioSession session, EditorDocument document)
	{
		if (_row == null || _modes == null)
		{
			return;
		}
		try
		{
			_session = session;
			long selection = session.SelectionVersion;
			if (_shownFor == (selection, document.Revision))
			{
				return;
			}
			_shownFor = (selection, document.Revision);
			ChangeSet changes = document.Project.Changes;
			_ids = session.SelectedIds
				.Where(id => changes.Added.TryGetValue(id, out AuthoredPlacement? a) && a.Mesh != null).ToList();
			_row.Visibility = _ids.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
			if (_ids.Count == 0)
			{
				return;
			}
			int stretched = _ids.Count(id => TextureScaleModes.Stretches(changes, id));
			_modes.Select(stretched == 0 ? "keep" : stretched == _ids.Count ? "stretch" : null);
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "texture-scale row not shown", ex);
		}
	}

	// Checks (SplineChecks "texture_row"): the row as shown, and a click on a choice or on restore when "click" is given.
	internal static void Check(JsonElement r, System.Text.Json.Nodes.JsonObject answer)
	{
		if (r.TryGetProperty("click", out JsonElement click))
		{
			Send(click.GetString() ?? "");
		}
		if (_session?.Document is EditorDocument document)
		{
			Show(_session, document);
		}
		answer["row_visible"] = _row?.Visibility == Visibility.Visible;
		answer["ids"] = string.Join(" ", _ids);
		answer["lit"] = _modes == null ? null : string.Join(" ", _modes.Panel.Children.OfType<Microsoft.UI.Xaml.Controls.Primitives.ToggleButton>().Select(b => b.IsChecked == true ? "on" : "off"));
	}

	private static void Send(string mode)
	{
		try
		{
			if (_ids.Count == 0)
			{
				return;
			}
			string request = JsonSerializer.Serialize(new { ids = _ids, mode });
			using JsonDocument json = JsonDocument.Parse(request);
			var reply = TextureScaleModes.Handle(json.RootElement);
			if (reply["error"] is { } error)
			{
				StudioLog.Warn(Part, $"texture scale “{mode}” refused: {error}");
			}
			else
			{
				StudioLog.Info(Part, $"texture scale “{mode}” on {_ids.Count} object(s), applied {reply["applied"]}");
			}
			_shownFor = (-1, -1);
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, $"texture scale “{mode}” not applied", ex);
		}
	}
}
