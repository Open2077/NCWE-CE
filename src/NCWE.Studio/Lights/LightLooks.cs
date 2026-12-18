// SPDX-License-Identifier: GPL-3.0-only
// The looks of the light settings.
// A look is a name and a value for every field. A light that follows one holds every value itself plus a snapshot of
// the look (LightStore: carrier "look"), so the export needs nothing of the look and a teammate's Studio exports the
// right light. Where looks come from:
// - the project's: the distinct looks its lights follow (a look no light follows leaves the project; save it to My
//   looks to keep it);
// - My looks: every project, studio-light-looks.json in the state folder;
// - built in: Studio's eight light presets (MainWindow.LightPresets, read by reflection), read-only.
// The look bar: the look of the selection, how many lights follow it and how many values this light changes; choosing
// a look applies it; Edit look sends the next edits to every light that follows it, in one undo step each.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using NCWE.Core;
using NCWE.Render;

namespace NCWE.Studio;

internal static class LightLookStore
{
	private const string Part = "lights";

	private static readonly string MyFile = StudioState.Setting("studio-light-looks.json");

	private static List<LightLook>? _mine;

	private static List<LightLook>? _builtIn;

	// The looks the project's lights follow, each with how many lights follow it.
	public static List<(LightLook Look, int Lights)> InProject(EditorDocument doc) =>
		doc.Project.Changes.Elements.Values
			.Where(e => e.Properties.Kind == ElementKind.Light)
			.Select(e => LightStore.LookOf(e.Properties))
			.OfType<LightLook>()
			.GroupBy(l => l.Id, StringComparer.Ordinal)
			.Select(g => (g.First(), g.Count()))
			.OrderBy(g => g.Item1.Name, StringComparer.CurrentCultureIgnoreCase)
			.ToList();

	public static IReadOnlyList<string> Followers(EditorDocument doc, string lookId) =>
		doc.Project.Changes.Elements.Values.Where(e => e.Properties.Kind == ElementKind.Light && LightStore.LookOf(e.Properties)?.Id == lookId).Select(e => e.Id).ToList();

	public static List<LightLook> Mine()
	{
		if (_mine != null)
		{
			return _mine;
		}
		_mine = new List<LightLook>();
		try
		{
			if (File.Exists(MyFile) && JsonNode.Parse(File.ReadAllText(MyFile)) is JsonArray list)
			{
				foreach (JsonObject o in list.OfType<JsonObject>())
				{
					var values = new Dictionary<string, object>(StringComparer.Ordinal);
					if (o["v"] is JsonObject v)
					{
						foreach (var (k, n) in v)
						{
							if (n is JsonValue value)
							{
								values[k] = value.GetValueKind() switch
								{
									JsonValueKind.Number => value.GetValue<double>(),
									JsonValueKind.True or JsonValueKind.False => value.GetValue<bool>(),
									_ => (object)value.ToString(),
								};
							}
						}
					}
					_mine.Add(new LightLook(o["id"]!.GetValue<string>(), o["name"]!.GetValue<string>(), values));
				}
			}
		}
		catch (Exception ex)
		{
			StudioLog.Warn(Part, $"My looks not read ({MyFile}): {ex.Message}");
		}
		return _mine;
	}

	public static void SaveMine(LightLook look)
	{
		List<LightLook> mine = Mine();
		mine.RemoveAll(l => l.Id == look.Id || string.Equals(l.Name, look.Name, StringComparison.CurrentCultureIgnoreCase));
		mine.Add(look);
		var list = new JsonArray(mine.Select(l => (JsonNode)new JsonObject
		{
			["id"] = l.Id,
			["name"] = l.Name,
			["v"] = new JsonObject(l.Values.Select(kv => new KeyValuePair<string, JsonNode?>(kv.Key, kv.Value switch
			{
				double d => JsonValue.Create(Math.Round(d, 6)),
				bool b => JsonValue.Create(b),
				string s => JsonValue.Create(s),
				_ => null,
			}))),
		}).ToArray());
		Directory.CreateDirectory(Path.GetDirectoryName(MyFile)!);
		string tmp = MyFile + ".tmp";
		File.WriteAllText(tmp, list.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
		File.Move(tmp, MyFile, overwrite: true);
		StudioLog.Info(Part, $"look \"{look.Name}\" saved to My looks ({MyFile})");
	}

	// Studio's eight presets (MainWindow.LightPresets: Name, Detail, Type, Kelvin, Color, Lumen, Radius), as looks.
	public static List<LightLook> BuiltIn(MainWindow mainWindow)
	{
		if (_builtIn != null)
		{
			return _builtIn;
		}
		_builtIn = new List<LightLook>();
		try
		{
			int i = 0;
			foreach (var preset in MainWindow.LightPresets)
			{
				ElementProperties p = ElementProperties.Preset(ElementKind.Light, preset.Type) with
				{
					Temperature = preset.Kelvin,
					Color = preset.Color,
					Intensity = preset.Lumen,
					Radius = preset.Radius,
				};
				_builtIn.Add(new LightLook("builtin:" + i++, preset.Name, LightStore.Snapshot(p)));
			}
		}
		catch (Exception ex)
		{
			StudioLog.Warn(Part, $"Studio's light presets not read: {ex.Message}");
		}
		return _builtIn;
	}

	public static LightLook New(string name, ElementProperties from) => new("look:" + Guid.NewGuid().ToString("N")[..10], name, LightStore.Snapshot(from));

	// A look's values with one field changed, for Edit look.
	public static LightLook With(LightLook look, string key, object value)
	{
		var values = new Dictionary<string, object>(look.Values, StringComparer.Ordinal) { [key] = value };
		return look with { Values = values };
	}
}

// The look bar: the drop-down of looks, Edit look, and the line under them.
internal sealed class LookBar
{
	public readonly StackPanel Panel = new() { Spacing = 4 };

	private readonly ComboBox _combo = new() { FontSize = 12, HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 140 };

	private readonly ToggleButton _edit = new() { FontSize = 12, Padding = new Thickness(8, 3, 8, 4) };

	private readonly TextBlock _editText = new() { Text = L.T("Edit preset") };

	private readonly DropDownButton _more = new() { FontSize = 12, Padding = new Thickness(6, 3, 4, 4), Content = new FontIcon { Glyph = "", FontSize = 12 } };

	private readonly TextBlock _line = new() { FontSize = 11, TextWrapping = TextWrapping.WrapWholeWords };

	private readonly List<LightLook?> _items = new();

	private bool _setting;

	public Action<LightLook?>? Chosen;

	public Action<bool>? EditToggled;

	public Action<string>? SaveAsLook;

	public Action? SaveToMine;

	public LookBar()
	{
		_edit.Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { new FontIcon { Glyph = "", FontSize = 12 }, _editText } };
		// Narrow: the button keeps its icon and its tooltip, the drop-down keeps the room for the look's name.
		Panel.SizeChanged += (_, e) => _editText.Visibility = e.NewSize.Width < 300 ? Visibility.Collapsed : Visibility.Visible;
		ToolTipService.SetToolTip(_edit, L.T("Edit preset: your next changes go to every light that follows this preset"));
		Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_combo, L.T("Preset"));
		var row = new Grid { ColumnSpacing = 6 };
		row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		Grid.SetColumn(_edit, 1);
		Grid.SetColumn(_more, 2);
		row.Children.Add(_combo);
		row.Children.Add(_edit);
		row.Children.Add(_more);
		_line.Foreground = LightUi.Brush("TextSecondaryBrush");
		Panel.Children.Add(row);
		Panel.Children.Add(_line);
		_combo.SelectionChanged += (_, _) =>
		{
			if (!_setting && _combo.SelectedIndex >= 0 && _combo.SelectedIndex < _items.Count && _combo.SelectedItem is not ComboBoxItem { IsEnabled: false })
			{
				Chosen?.Invoke(_items[_combo.SelectedIndex]);
			}
		};
		_edit.Click += (_, _) => EditToggled?.Invoke(_edit.IsChecked == true);
		var menu = new MenuFlyout();
		var saveAs = new MenuFlyoutItem { Text = L.T("Save as a new preset…") };
		saveAs.Click += (_, _) => AskName();
		var mine = new MenuFlyoutItem { Text = L.T("Save this preset to My presets (every project)") };
		mine.Click += (_, _) => SaveToMine?.Invoke();
		menu.Items.Add(saveAs);
		menu.Items.Add(mine);
		_more.Flyout = menu;
		ToolTipService.SetToolTip(_more, L.T("More: save as a new preset, save to My presets"));
	}

	public bool Editing => _edit.IsChecked == true;

	public void StopEditing() => _edit.IsChecked = false;

	// project: the project's looks with their follower counts; mine and builtIn; current: the selection's look (null:
	// none, or several); line: the sentence under the bar.
	public void Show(List<(LightLook Look, int Lights)> project, List<LightLook> mine, List<LightLook> builtIn, LightLook? current, bool mixed, string line, bool editable)
	{
		_setting = true;
		try
		{
			_items.Clear();
			_combo.Items.Clear();
			Add(null, mixed ? L.T("Several presets") : L.T("No preset: own values"));
			Header(L.T("This project"));
			foreach (var (look, n) in project)
			{
				Add(look, L.F("{0} · {1} lights", look.Name, n));
			}
			if (current != null && project.All(p => p.Look.Id != current.Id))
			{
				Add(current, current.Name);
			}
			if (mine.Count > 0)
			{
				Header(L.T("My presets"));
				foreach (LightLook look in mine)
				{
					Add(look, look.Name);
				}
			}
			if (builtIn.Count > 0)
			{
				Header(L.T("Built in"));
				foreach (LightLook look in builtIn)
				{
					Add(look, look.Name);
				}
			}
			int index = current == null ? 0 : _items.FindIndex(l => l?.Id == current.Id);
			_combo.SelectedIndex = Math.Max(0, index);
			_edit.IsEnabled = current != null && !mixed && editable && !current.Id.StartsWith("builtin:", StringComparison.Ordinal);
			if (!_edit.IsEnabled)
			{
				_edit.IsChecked = false;
			}
			_combo.IsEnabled = editable;
			_more.IsEnabled = editable;
			_line.Text = line;
		}
		finally
		{
			_setting = false;
		}
	}

	private void Add(LightLook? look, string text)
	{
		_items.Add(look);
		_combo.Items.Add(new ComboBoxItem { Content = text });
	}

	private void Header(string text)
	{
		_items.Add(null);
		_combo.Items.Add(new ComboBoxItem { Content = text, IsEnabled = false, FontSize = 11, Foreground = LightUi.Brush("TextTertiaryBrush") });
	}

	private void AskName()
	{
		var box = new TextBox { PlaceholderText = L.T("Name of the preset"), Width = 220 };
		var ok = new Button { Content = L.T("Save"), Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
		var flyout = new Flyout { Content = new StackPanel { Spacing = 8, Children = { box, ok } } };
		void Done()
		{
			string name = box.Text.Trim();
			if (name.Length > 0)
			{
				flyout.Hide();
				SaveAsLook?.Invoke(name);
			}
		}
		ok.Click += (_, _) => Done();
		box.KeyDown += (_, e) =>
		{
			if (e.Key == Windows.System.VirtualKey.Enter)
			{
				Done();
			}
		};
		flyout.ShowAt(_more);
		box.Focus(FocusState.Programmatic);
	}
}
