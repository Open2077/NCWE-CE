// SPDX-License-Identifier: GPL-3.0-only
// The material sheet's editors. A project material of kind Instance
// has its values edited in place: number, colour, vector, true or false, name, a texture by "Choose a file…" or a
// resource path. Other kinds keep Studio's dialog (Edit…).
// Each commit (Enter, Tab, leaving the field, closing the colour flyout) is one StudioSession.UpdateProjectMaterial:
// one "Edit material" undo step, sent to the collaboration, the path of Studio's own dialog. Never one per keystroke:
// while typing, the mesh shows the value as a trial (StudioSession.TrialOf), ended at the commit.
// Studio rebuilds its Materials section on every edit and every undo. The sheet never rebuilds while one of its
// fields has the focus: the rebuild waits until the focus leaves the fields, then the sheet keeps its height, its
// scroll and the focused field (by its key).
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using NCWE.Core;
using NCWE.Formats.CustomMeshes;
using Windows.System;
using Windows.UI;
using NCWE.Render;
using NCWE.Studio.Session;

namespace NCWE.Studio;

// A field of the sheet: its key, to find it again after a rebuild, and what Esc does in it.
internal sealed record FieldKey(string Key, Action Cancel);

internal static partial class MaterialSheet
{
	private static bool _pendingRebuild;

	private static readonly object TrialOwner = new();

	// The sheet edits in place: a project instance, its own level, a world open for writing.
	private static bool Editable(StudioSession s, ShownSheet shown) =>
		_level == 0 && shown.Fact.Origin == SlotOrigin.Project && shown.Fact.Worn?.Material.Kind == CustomMaterialKind.Instance
		&& !shown.Sheet.ReadOnly && !MaterialStudio.Document(s).ReadOnly;

	// ---- Commit -------------------------------------------------------------------------------------

	private static ProjectMaterial? Current(StudioSession s, ShownSheet shown) =>
		shown.Fact.Worn is { } worn && MaterialStudio.Document(s).Materials.TryGetValue(worn.Id, out ProjectMaterial? pm) ? pm : null;

	// One commit: the parameters changed, validated, written by Studio in one undo step. Null when it went through,
	// else the reason, shown under the field.
	private static string? Commit(StudioSession s, ShownSheet shown, string what, Func<ImmutableArray<MaterialParameter>, ImmutableArray<MaterialParameter>> change)
	{
		EndTry(s);
		if (Current(s, shown) is not { } pm)
		{
			return L.T("This material is no longer in the project.");
		}
		ImmutableArray<MaterialParameter> before = pm.Material.Parameters.IsDefault ? ImmutableArray<MaterialParameter>.Empty : pm.Material.Parameters;
		ImmutableArray<MaterialParameter> after;
		try
		{
			after = change(before).Select(p => p.Validated()).ToImmutableArray();
			_ = (pm with { Material = pm.Material with { Parameters = after } }).Validated();
		}
		catch (InvalidDataException ex)
		{
			StudioLog.Warn(Part, $"value refused, {what}: {ex.Message}");
			return ex.Message;
		}
		if (after.Length == before.Length && after.Zip(before).All(x => SameValue(x.First, x.Second)))
		{
			return null;
		}
		MaterialStudio.SetError(s, "");
		MaterialStudio.UpdateProjectMaterial(s, pm with { Material = pm.Material with { Parameters = after } });
		// Studio's Apply keeps a refusal in StudioSession.Error rather than throwing it.
		if (MaterialStudio.Error(s) is { Length: > 0 } error)
		{
			StudioLog.Warn(Part, $"value refused by Studio, {what}: {error}");
			return error;
		}
		StudioLog.Info(Part, $"value {what} on {pm.Name}, undo step \"{MaterialStudio.Document(s).UndoName}\"");
		// Studio does not always rebuild its Materials section after an edit of a project material: the sheet
		// reads the slots again itself (a field that keeps the focus defers the sheet, as for Studio's rebuilds).
		RenderMenu.Later(() => Guard("refresh after an edit", Refresh));
		return null;
	}

	// MaterialParameter's own equality compares its numbers by reference: by value here.
	private static bool SameValue(MaterialParameter a, MaterialParameter b) =>
		a.Name == b.Name && a.Type == b.Type && a.Text == b.Text && a.ResourceType == b.ResourceType
		&& (a.Numbers.IsDefault ? ImmutableArray<float>.Empty : a.Numbers).SequenceEqual(b.Numbers.IsDefault ? ImmutableArray<float>.Empty : b.Numbers);

	private static ImmutableArray<MaterialParameter> With(ImmutableArray<MaterialParameter> list, MaterialParameter p)
	{
		int i = list.IndexOf(list.FirstOrDefault(x => x.Name == p.Name)!);
		return i >= 0 ? list.SetItem(i, p) : list.Add(p);
	}

	private static ImmutableArray<MaterialParameter> Without(ImmutableArray<MaterialParameter> list, string name) => list.RemoveAll(x => x.Name == name);

	// The look of a value while it is typed: a trial on this slot of the selected meshes, never saved.
	private static void Try(StudioSession s, ShownSheet shown, MaterialParameter p)
	{
		if (Current(s, shown) is not { } pm)
		{
			return;
		}
		ImmutableArray<MaterialParameter> list = pm.Material.Parameters.IsDefault ? ImmutableArray<MaterialParameter>.Empty : pm.Material.Parameters;
		object? trial = MaterialStudio.TrialOf(s, _ids, new[] { shown.Fact.Name }, pm.Material with { Parameters = With(list, p) });
		if (trial != null)
		{
			MaterialStudio.TryMaterial(s, trial, TrialOwner);
		}
	}

	private static void EndTry(StudioSession s) => MaterialStudio.EndTrial(s, TrialOwner);

	// ---- Rebuild around the focus -------------------------------------------------------------------

	private static bool FieldFocused() =>
		Host.XamlRoot != null && FocusManager.GetFocusedElement(Host.XamlRoot) is FrameworkElement { Tag: FieldKey } f && Inside(f);

	private static string? FocusedKey() =>
		Host.XamlRoot != null && FocusManager.GetFocusedElement(Host.XamlRoot) is FrameworkElement { Tag: FieldKey key } f && Inside(f) ? key.Key : null;

	// A rebuild Studio asked for (an edit, an undo, a peer's change) waits while a field has the focus.
	private static void FieldLeft(StudioSession s)
	{
		RenderMenu.Later(() => Guard("rebuild after a field", () =>
		{
			if (_pendingRebuild && !FieldFocused())
			{
				_pendingRebuild = false;
				BuildSheet(s);
			}
		}));
	}

	private static void RestoreFocus(string? key)
	{
		if (key == null)
		{
			return;
		}
		RenderMenu.Later(() => Guard("focus back", () =>
		{
			if (Find(Sheet, key) is Control c)
			{
				c.Focus(FocusState.Programmatic);
			}
		}));
	}

	private static DependencyObject? Find(DependencyObject root, string key)
	{
		if (root is FrameworkElement { Tag: FieldKey k } && k.Key == key)
		{
			return root;
		}
		int n = VisualTreeHelper.GetChildrenCount(root);
		for (int i = 0; i < n; i++)
		{
			if (Find(VisualTreeHelper.GetChild(root, i), key) is { } found)
			{
				return found;
			}
		}
		return null;
	}

	// ---- Editors ------------------------------------------------------------------------------------

	// The editor of a value set here, with its error line under it.
	private static FrameworkElement ValueEditor(StudioSession s, ShownSheet shown, ValueFact v, TextBlock error)
	{
		MaterialParameter p = v.Value;
		string key = "value:" + p.Name;
		void Show(string? reason)
		{
			error.Text = reason ?? "";
			error.Visibility = reason == null ? Visibility.Collapsed : Visibility.Visible;
		}
		switch (p.Type)
		{
			case MaterialParameterType.Bool:
			{
				var box = new CheckBox { IsChecked = !p.Numbers.IsDefault && p.Numbers.Length > 0 && p.Numbers[0] != 0, MinWidth = 0, Tag = new FieldKey(key, () => { }) };
				AutomationProperties.SetName(box, p.Name);
				box.Click += (_, _) => Guard("bool", () =>
				{
					string? refused = Commit(s, shown, $"set {p.Name} {(box.IsChecked == true ? "false→true" : "true→false")}", l => With(l, p with { Numbers = ImmutableArray.Create(box.IsChecked == true ? 1f : 0f) }));
					Show(refused);
					if (refused != null)
					{
						box.IsChecked = !box.IsChecked;
					}
				});
				return box;
			}
			case MaterialParameterType.Resource when p.IsTexture:
			{
				// The file name, then Choose a file…, which goes under it in a narrow row.
				var line = new FlowPanel { Spacing = 8, RowSpacing = 4 };
				var name = new TextBlock { Text = MaterialValues.Text(p), FontSize = 13, FontFamily = Font("MonoFont"), Foreground = Brush("TextPrimaryBrush"), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 200 };
				ToolTipService.SetToolTip(name, MaterialValues.FullText(p));
				Button choose = TextButton(Glyphs.OpenFile, L.T("Choose a file…"), L.T("An image from this PC, copied into your bank's textures"));
				choose.Tag = new FieldKey(key, () => { });
				choose.Click += async (_, _) =>
				{
					try
					{
						string? file = await _m!.PickFile(Microsoft.Windows.Storage.Pickers.PickerLocationId.PicturesLibrary, TextureFiles.ImageExtensions);
						if (file == null)
						{
							return;
						}
						string? added = MaterialStudio.AddMaterialTexture(s, file);
						if (added == null)
						{
							Show(L.T("The image was not copied into the bank: Studio's status bar says why."));
							return;
						}
						Show(Commit(s, shown, $"set {p.Name} {MaterialValues.Text(p)}→{added}", l => With(l, p with { Text = MaterialParameter.FilePrefix + added })));
					}
					catch (Exception ex)
					{
						StudioLog.Error(Part, "choose a file failed", ex);
					}
				};
				line.Children.Add(name);
				line.Children.Add(choose);
				return line;
			}
			case MaterialParameterType.Color:
				return ColorEditor(s, shown, p, key, Show);
			default:
			{
				double width = p.Type == MaterialParameterType.Float ? 96 : 300;
				string original = p.Type == MaterialParameterType.Resource ? p.Text : MaterialValues.Text(p);
				var box = new TextBox { Text = original, MaxWidth = width, MinWidth = 72, Height = 28, MinHeight = 28, FontSize = 13, FontFamily = Font("MonoFont"), Padding = new Thickness(8, 4, 8, 4), HorizontalAlignment = p.Type == MaterialParameterType.Float ? HorizontalAlignment.Left : HorizontalAlignment.Stretch };
				if (p.Type == MaterialParameterType.Float)
				{
					box.Width = width;
				}
				AutomationProperties.SetName(box, p.Name);
				string committed = original;
				box.Tag = new FieldKey(key, () => { box.Text = committed; EndTry(s); Show(null); });
				box.TextChanged += (_, _) => Guard("typing", () =>
				{
					(MaterialParameter? next, string? reason) = Parse(p, box.Text);
					Show(reason);
					box.BorderBrush = reason == null ? Hex("#808590") : Brush("DangerBrush");
					if (next != null)
					{
						Try(s, shown, next);
					}
				});
				void Save()
				{
					if (box.Text == committed)
					{
						EndTry(s);
						return;
					}
					(MaterialParameter? next, string? reason) = Parse(p, box.Text);
					if (next == null)
					{
						Show(reason);
						return;
					}
					string? refused = Commit(s, shown, $"set {p.Name} {committed}→{box.Text}", l => With(l, next));
					Show(refused);
					if (refused == null)
					{
						committed = box.Text;
					}
				}
				box.KeyDown += (_, e) => Guard("field key", () =>
				{
					if (e.Key == VirtualKey.Enter)
					{
						Save();
						e.Handled = true;
					}
				});
				box.LostFocus += (_, _) => Guard("field left", () => { Save(); FieldLeft(s); });
				box.BorderBrush = Hex("#808590");
				return box;
			}
		}
	}

	// A typed value read back: numbers with a point or the culture's comma, vectors and colours split on ", " or ";".
	private static (MaterialParameter?, string?) Parse(MaterialParameter p, string text)
	{
		string t = text.Trim();
		switch (p.Type)
		{
			case MaterialParameterType.Float:
				return Number(t) is float f ? (p with { Numbers = ImmutableArray.Create(f) }, null) : (null, L.T("A number, like 0.5."));
			case MaterialParameterType.Vector:
			{
				float[]? parts = Numbers(t);
				if (parts == null || parts.Length is 0 or > 4)
				{
					return (null, L.T("One to four numbers, separated by “, ” or “;”."));
				}
				float[] four = (p.Numbers.IsDefault ? new float[4] : p.Numbers.ToArray()).Concat(new float[4]).Take(4).ToArray();
				parts.CopyTo(four, 0);
				return (p with { Numbers = four.ToImmutableArray() }, null);
			}
			case MaterialParameterType.Color:
			{
				float[]? parts = Numbers(t);
				if (parts == null || parts.Length is < 3 or > 4 || parts.Any(x => x is < 0 or > 255))
				{
					return (null, L.T("Three or four channels from 0 to 255: red, green, blue, opacity."));
				}
				return (p with { Numbers = (parts.Length == 4 ? parts : parts.Append(255f)).ToImmutableArray() }, null);
			}
			case MaterialParameterType.Name:
				return t.Length <= 512 ? (p with { Text = t }, null) : (null, L.T("512 characters at most."));
			case MaterialParameterType.Resource:
				return t.Length <= 512 ? (p with { Text = t.Replace('/', '\\') }, null) : (null, L.T("512 characters at most."));
			default:
				return (null, L.T("This kind of value is not edited here."));
		}
	}

	private static float? Number(string t)
	{
		string n = t.Replace(',', '.');
		return float.TryParse(n, NumberStyles.Float, CultureInfo.InvariantCulture, out float f) && float.IsFinite(f) ? f : null;
	}

	private static float[]? Numbers(string t)
	{
		string[] parts = t.Split(new[] { ", ", ";", " ", "\t" }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
		if (parts.Length == 1 && t.Count(c => c == ',') >= 2)
		{
			// "255,196,140": commas alone separate the channels.
			parts = t.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
		}
		var list = new List<float>(parts.Length);
		foreach (string part in parts)
		{
			if (Number(part) is not float f)
			{
				return null;
			}
			list.Add(f);
		}
		return list.ToArray();
	}

	// A colour: its swatch opens WinUI's colour picker (the mesh follows it), and its channels are typed beside it.
	private static FrameworkElement ColorEditor(StudioSession s, ShownSheet shown, MaterialParameter p, string key, Action<string?> show)
	{
		float[] n = p.Numbers.IsDefault || p.Numbers.Length < 3 ? new[] { 255f, 255f, 255f, 255f } : p.Numbers.ToArray();
		Color Of(float[] c) => Color.FromArgb(255, Byte(c[0]), Byte(c[1]), Byte(c[2]));
		var swatch = new Border { Width = 18, Height = 18, CornerRadius = new CornerRadius(2), Background = new SolidColorBrush(Of(n)) };
		var pickerButton = new Button { Content = swatch, Width = 28, Height = 28, MinWidth = 0, Padding = new Thickness(4), Tag = new FieldKey(key + ":swatch", () => { }) };
		ToolTipService.SetToolTip(pickerButton, L.T("Choose the colour"));
		AutomationProperties.SetName(pickerButton, p.Name);
		var picker = new ColorPicker { Color = Of(n), IsAlphaEnabled = false, IsMoreButtonVisible = false, ColorSpectrumShape = ColorSpectrumShape.Ring };
		var flyout = new Flyout { Content = picker, Placement = FlyoutPlacementMode.Left };
		pickerButton.Flyout = flyout;
		MaterialParameter Picked() => p with { Numbers = ImmutableArray.Create((float)picker.Color.R, picker.Color.G, picker.Color.B, n.Length > 3 ? n[3] : 255f) };
		picker.ColorChanged += (_, _) => Guard("colour", () => Try(s, shown, Picked()));
		flyout.Closed += (_, _) => Guard("colour chosen", () =>
		{
			if (picker.Color != Of(n))
			{
				MaterialParameter next = Picked();
				show(Commit(s, shown, $"set {p.Name} {MaterialValues.Text(p)}→{MaterialValues.Text(next)}", l => With(l, next)));
			}
			else
			{
				EndTry(s);
			}
			FieldLeft(s);
		});
		var text = new TextBox { Text = MaterialValues.Text(p), MaxWidth = 260, MinWidth = 96, HorizontalAlignment = HorizontalAlignment.Stretch, Height = 28, MinHeight = 28, FontSize = 13, FontFamily = Font("MonoFont"), Padding = new Thickness(8, 4, 8, 4), BorderBrush = Hex("#808590") };
		AutomationProperties.SetName(text, p.Name);
		string committed = text.Text;
		text.Tag = new FieldKey(key, () => { text.Text = committed; EndTry(s); show(null); });
		text.TextChanged += (_, _) => Guard("typing colour", () =>
		{
			(MaterialParameter? next, string? reason) = Parse(p, text.Text);
			show(reason);
			if (next != null)
			{
				swatch.Background = new SolidColorBrush(Of(next.Numbers.ToArray()));
				Try(s, shown, next);
			}
		});
		void Save()
		{
			if (text.Text == committed)
			{
				EndTry(s);
				return;
			}
			(MaterialParameter? next, string? reason) = Parse(p, text.Text);
			if (next == null)
			{
				show(reason);
				return;
			}
			string? refused = Commit(s, shown, $"set {p.Name} {committed}→{text.Text}", l => With(l, next));
			show(refused);
			if (refused == null)
			{
				committed = text.Text;
			}
		}
		text.KeyDown += (_, e) => Guard("colour key", () =>
		{
			if (e.Key == VirtualKey.Enter)
			{
				Save();
				e.Handled = true;
			}
		});
		text.LostFocus += (_, _) => Guard("colour left", () => { Save(); FieldLeft(s); });
		var editor = new Grid { ColumnSpacing = 8 };
		editor.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		editor.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		Grid.SetColumn(text, 1);
		editor.Children.Add(pickerButton);
		editor.Children.Add(text);
		return editor;
	}

	// Reset: the value goes back to its base (it is no longer set here).
	private static Button ResetValue(StudioSession s, ShownSheet shown, ValueFact v)
	{
		string back = v.Replaces != null ? L.F("Reset to {0} · {1}", MaterialValues.Text(v.Replaces), v.ReplacesWhere) : L.T("Reset: the shader's default comes back");
		Button reset = IconButton(Glyphs.Reset, back);
		reset.Click += (_, _) => Guard("reset", () =>
		{
			if (Commit(s, shown, $"reset {v.Value.Name} {MaterialValues.Text(v.Value)}→{(v.Replaces != null ? MaterialValues.Text(v.Replaces) : "default")}", l => Without(l, v.Value.Name)) is { } refused)
			{
				MaterialStudio.SetError(s, refused);
			}
			_pendingRebuild = true;
			FieldLeft(s);
		});
		return reset;
	}

	// Set an inherited value here: a copy of it at this level, then edited in place.
	private static Button SetHere(StudioSession s, ShownSheet shown, ValueFact v)
	{
		Button set = TextButton(Glyphs.Add, L.T("Set here"), L.T("Sets this value on this material, starting from the value it inherits"));
		set.Click += (_, _) => Guard("set here", () =>
		{
			if (Commit(s, shown, $"set here {v.Value.Name} {MaterialValues.Text(v.Value)}", l => With(l, v.Value)) is { } refused)
			{
				MaterialStudio.SetError(s, refused);
			}
			_allValues = false;
			_pendingRebuild = true;
			FieldLeft(s);
		});
		return set;
	}

	// Rename the project material: its title becomes a field (the Rename button beside it).
	private static FrameworkElement RenameBox(StudioSession s, ShownSheet shown, Action done)
	{
		string original = shown.Fact.Worn!.Name;
		var box = new TextBox { Text = original, FontSize = 16, Height = 32, MinHeight = 32, Padding = new Thickness(8, 4, 8, 4), BorderBrush = Hex("#808590") };
		AutomationProperties.SetName(box, L.T("Name of the material"));
		var error = new TextBlock { FontSize = 12, Foreground = Hex("#F08C8C"), TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
		bool closed = false;
		void Close(bool save)
		{
			if (closed)
			{
				return;
			}
			if (save && box.Text.Trim() != original)
			{
				string name = box.Text.Trim();
				if (name.Length == 0)
				{
					error.Text = L.T("A material needs a name.");
					error.Visibility = Visibility.Visible;
					return;
				}
				if (Current(s, shown) is { } pm)
				{
					MaterialStudio.UpdateProjectMaterial(s, pm with { Name = name.Length > 200 ? name[..200] : name });
					RenderMenu.Later(() => Guard("refresh after a rename", Refresh));
					StudioLog.Info(Part, $"renamed {original}→{name}, one undo step \"Edit material\"");
				}
			}
			closed = true;
			done();
		}
		box.Tag = new FieldKey("rename", () => Close(false));
		box.KeyDown += (_, e) => Guard("rename key", () =>
		{
			if (e.Key == VirtualKey.Enter)
			{
				Close(true);
				e.Handled = true;
			}
		});
		box.LostFocus += (_, _) => Guard("rename left", () => { Close(true); FieldLeft(s); });
		box.Loaded += (_, _) => { box.Focus(FocusState.Programmatic); box.SelectAll(); };
		return new StackPanel { Spacing = 4, Children = { box, error } };
	}
}
