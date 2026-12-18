// SPDX-License-Identifier: GPL-3.0-only
// The "Create an instance…" flyout of the material sheet. Its base is a game material file of the chain (.mi or the shader), or, for a material stored inside
// the mesh, a copy of it on its own base (as Studio's "Edit a copy" does). It is saved in this project, or in the bank,
// and put on the slot it was opened from. Created through Studio's own calls: ApplyMaterial with the new material
// (one undo step) or AddProjectMaterial, SaveBankMaterial then ApplyBankMaterial for the bank (the bank is not undone).
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using NCWE.Core;
using Windows.System;
using NCWE.Render;
using NCWE.Formats;
using NCWE.Studio.Session;

namespace NCWE.Studio;

// One base the new instance can take: a game file, or a copy of the slot's own material.
internal sealed record BaseChoice(string Label, string? Path, ImmutableArray<MaterialParameter> Copied, string? BaseOfCopy, string? Display = null);

internal static partial class MaterialSheet
{
	private static List<BaseChoice> BaseChoices(ShownSheet shown)
	{
		var list = new List<BaseChoice>();
		IReadOnlyList<ChainLevel> levels = shown.Chain.Levels;
		ChainLevel? first = levels.FirstOrDefault();
		if (shown.Fact.Origin == SlotOrigin.Local && shown.Sheet.Definition is { Kind: CustomMaterialKind.Instance } own && own.BaseMaterial != null)
		{
			list.Add(new BaseChoice(L.F("A copy of the mesh's own material, on {0}", Path.GetFileName(own.BaseMaterial)), null, own.Parameters.IsDefault ? ImmutableArray<MaterialParameter>.Empty : own.Parameters, own.BaseMaterial));
		}
		foreach (ChainLevel level in levels.Where(l => l.Path != null && l.Error == null && !l.Path.StartsWith(ProjectMaterial.Prefix, StringComparison.Ordinal)))
		{
			string label = level.Role == LevelRole.Shader ? L.F("{0}, the game shader", level.Name) : level == first ? L.F("{0}, the material this slot wears", level.Name) : L.F("{0}, its base", level.Name);
			list.Add(new BaseChoice(label, level.Path, ImmutableArray<MaterialParameter>.Empty, null));
		}
		// A project instance or a project game material as base, once Studio's hooks draw and export it.
		if (MaterialBases.Hooked && _m?.Session is { } s)
		{
			foreach (ProjectMaterial pm in MaterialStudio.Document(s).Materials.Values.Where(m => m.Material.Kind is CustomMaterialKind.Instance or CustomMaterialKind.Game).OrderBy(m => m.Name, StringComparer.CurrentCultureIgnoreCase))
			{
				list.Add(new BaseChoice(L.F("{0}, a material of this project", pm.Name), pm.Id, ImmutableArray<MaterialParameter>.Empty, null, pm.Name));
			}
		}
		return list;
	}

	private static Flyout CreateFlyout(StudioSession s, ShownSheet shown)
	{
		List<BaseChoice> bases = BaseChoices(shown);
		string slot = shown.Fact.Name;
		string id = ProjectMaterial.NewId();
		var panel = new StackPanel { Spacing = 10, Width = 460 };
		panel.Children.Add(new TextBlock { Text = L.T("Create an instance"), FontSize = 16, FontWeight = FontWeights.SemiBold, Foreground = Brush("TextPrimaryBrush") });
		var sentence = new TextBlock { FontSize = 13, Foreground = Brush("TextSecondaryBrush"), TextWrapping = TextWrapping.Wrap };
		panel.Children.Add(sentence);

		var baseBox = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, FontSize = 13 };
		foreach (BaseChoice b in bases)
		{
			baseBox.Items.Add(new ComboBoxItem { Content = b.Label, Tag = b });
		}
		baseBox.SelectedIndex = bases.Count > 0 ? 0 : -1;
		AutomationProperties.SetName(baseBox, L.T("Base"));
		panel.Children.Add(Labelled(L.T("Base"), baseBox));

		var name = new TextBox { Text = L.F("{0} instance", shown.Sheet.Title), FontSize = 13, Height = 32, MinHeight = 32 };
		AutomationProperties.SetName(name, L.T("Name"));
		var nameError = new TextBlock { FontSize = 12, Foreground = Hex("#F08C8C"), Visibility = Visibility.Collapsed };
		panel.Children.Add(Labelled(L.T("Name"), new StackPanel { Spacing = 4, Children = { name, nameError } }));

		var inProject = new RadioButton { Content = L.T("This project"), GroupName = "ncwe-create-place", IsChecked = true, MinWidth = 0 };
		var inBank = new RadioButton { Content = L.T("Your bank"), GroupName = "ncwe-create-place", MinWidth = 0 };
		panel.Children.Add(Labelled(L.T("Save in"), new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16, Children = { inProject, inBank } }));

		var putOn = new CheckBox { Content = L.F("Put it on slot {0}", slot), IsChecked = _editable, IsEnabled = _editable, MinWidth = 0 };
		if (!_editable)
		{
			ToolTipService.SetToolTip(putOn, _reason);
		}
		panel.Children.Add(Labelled("", putOn));

		var file = new TextBlock { FontSize = 12, FontFamily = Font("MonoFont"), Foreground = Brush("TextSecondaryBrush"), TextTrimming = TextTrimming.CharacterEllipsis };
		panel.Children.Add(Labelled(L.T("Its file"), file));

		Button create = Filled(Glyphs.Add, L.T("Create"), primary: true, L.T("Creates the instance (Enter)"));
		Button cancel = Filled(Glyphs.Close, L.T("Cancel"), primary: false, L.T("Closes without creating (Esc)"));
		panel.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, create } });

		var style = new Style(typeof(FlyoutPresenter));
		style.Setters.Add(new Setter(FrameworkElement.MaxWidthProperty, 520.0));
		style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(16, 14, 16, 16)));
		style.Setters.Add(new Setter(Control.BackgroundProperty, Hex("#2B2D31")));
		var flyout = new Flyout { Content = panel, Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft, FlyoutPresenterStyle = style, ShouldConstrainToRootBounds = true };

		BaseChoice? Chosen() => (baseBox.SelectedItem as ComboBoxItem)?.Tag as BaseChoice;
		void Describe()
		{
			BaseChoice? b = Chosen();
			string baseName = b == null ? "" : b.Display ?? Path.GetFileName(b.Path ?? b.BaseOfCopy ?? "");
			sentence.Text = b == null ? L.T("This material has no base a new instance can take.")
				: b.Path == null ? L.F("A new material that starts with the values of the mesh's own material, on its base {0}. You then change what you want.", baseName)
				: L.F("A new material based on {0}: it starts with no value of its own and changes only what you set.", baseName);
			string key = id[ProjectMaterial.Prefix.Length..];
			file.Text = inBank.IsChecked == true ? L.F("In your bank, as “{0}”", name.Text.Trim())
				: MaterialPaths.Folder(MaterialStudio.Document(s).Project.Id) + "\\" + key + "\\" + key + ".mi";
			ToolTipService.SetToolTip(file, file.Text);
			create.IsEnabled = b != null && !MaterialStudio.Document(s).ReadOnly;
		}
		baseBox.SelectionChanged += (_, _) => Guard("create base", Describe);
		inProject.Checked += (_, _) => Guard("create place", Describe);
		inBank.Checked += (_, _) => Guard("create place", Describe);
		name.TextChanged += (_, _) => Guard("create name", () => { nameError.Visibility = Visibility.Collapsed; Describe(); });
		Describe();

		void Create()
		{
			string text = name.Text.Trim();
			if (text.Length == 0)
			{
				nameError.Text = L.T("An instance needs a name.");
				nameError.Visibility = Visibility.Visible;
				name.Focus(FocusState.Programmatic);
				return;
			}
			if (Chosen() is not { } b)
			{
				return;
			}
			var material = new CustomMaterial(text) { Kind = CustomMaterialKind.Instance, BaseMaterial = b.Path ?? b.BaseOfCopy, Parameters = b.Copied };
			if (MaterialBases.IsProjectBase(material.BaseMaterial))
			{
				// The project base as it is now: deleted, looping, too deep or not ending on a game file is refused here,
				// before the preview and the export meet it.
				try
				{
					_ = MaterialBases.Flatten(MaterialStudio.Document(s).Materials, material);
				}
				catch (System.IO.InvalidDataException ex)
				{
					nameError.Text = ex.Message;
					nameError.Visibility = Visibility.Visible;
					return;
				}
			}
			bool wear = putOn.IsChecked == true && _editable;
			if (inBank.IsChecked == true)
			{
				string meshName = Path.GetFileNameWithoutExtension(_mesh!.Path);
				var asset = new MaterialAsset(MaterialAsset.NewId(text), text, material) { Source = L.F("material sheet, slot {0} of {1}", slot, meshName), Category = meshName };
				if (MaterialStudio.SaveBankMaterial(s, asset) is MaterialAsset saved)
				{
					if (wear)
					{
						_m!.Applied(s, MaterialStudio.ApplyBankMaterial(s, _ids, slot, saved.Id));
					}
					StudioLog.Info(Part, $"instance created in the bank: {saved.Id} on {material.BaseMaterial}{(wear ? ", put on slot " + slot : "")}");
				}
			}
			else
			{
				var pm = new ProjectMaterial(id, text, material);
				if (wear)
				{
					_m!.Applied(s, MaterialStudio.ApplyMaterial(s, _ids, slot, pm.Id, new[] { pm }));
				}
				else
				{
					MaterialStudio.AddProjectMaterial(s, pm);
				}
				StudioLog.Info(Part, $"instance created in the project: {pm.Id} \"{text}\" on {material.BaseMaterial}, {b.Copied.Length} value(s) copied{(wear ? ", put on slot " + slot : "")}");
			}
			flyout.Hide();
		}
		create.Click += (_, _) => Guard("create", Create);
		cancel.Click += (_, _) => flyout.Hide();
		name.KeyDown += (_, e) =>
		{
			if (e.Key == VirtualKey.Enter)
			{
				e.Handled = true;
				Guard("create", Create);
			}
		};
		// The bases as they are when the flyout opens: project materials may have come or gone since the sheet was built.
		flyout.Opening += (_, _) => Guard("create bases", () =>
		{
			string? chosen = Chosen()?.Path ?? Chosen()?.BaseOfCopy;
			baseBox.Items.Clear();
			foreach (BaseChoice b in BaseChoices(shown))
			{
				baseBox.Items.Add(new ComboBoxItem { Content = b.Label, Tag = b });
			}
			int keep = baseBox.Items.Cast<ComboBoxItem>().ToList().FindIndex(i => i.Tag is BaseChoice b && (b.Path ?? b.BaseOfCopy) == chosen);
			baseBox.SelectedIndex = keep >= 0 ? keep : baseBox.Items.Count > 0 ? 0 : -1;
			nameError.Visibility = Visibility.Collapsed;
			Describe();
		});
		flyout.Opened += (_, _) => { name.Focus(FocusState.Programmatic); name.SelectAll(); };
		return flyout;
	}

	private static Grid Labelled(string label, FrameworkElement control)
	{
		var grid = new Grid { ColumnSpacing = 12 };
		grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
		grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		grid.Children.Add(new TextBlock { Text = label, FontSize = 12, Foreground = Brush("TextSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center });
		Grid.SetColumn(control, 1);
		grid.Children.Add(control);
		return grid;
	}
}
