// SPDX-License-Identifier: GPL-3.0-only
// Checks of the material sheet by capture, without the screen.
// NCWE_MATERIALS_STEPS="open:1,wait:2,capture:open,scroll:end,capture:pinned,close,capture:closed" runs once
// per mesh, after the first slot rows of a newly selected mesh are built (materials_check.py places the test meshes
// and selects them one after the other). Captures are named <mesh file>-<name>.
// Steps, 1.5 s apart: open:<slot index, name or "first" drawn>, close, fold, scroll:end|top|+<px>|-<px>, wait:<s>,
// focus:<slot index>, slot-menu:<name> (the open row's More menu), sidebar:<px>, outliner:<px>|restore, picker:<tab>=<query>, pick-read:<n>, pick-close, capture-popup:<name> (the picker),
// preview (Studio's material viewer on the open slot), capture-dialog:<name> (that dialog), dialog-close,
// column:on|off, capture-window:<name> (the whole window), set:<name or first>=<number>, undo, based (a project instance on the open slot's game base, an instance of it put on the slot,
// a loop refused) and capture:<name>, which renders Studio's sidebar into %TEMP%\ncwe-materials-check-<name>.bgra
// (two int32, width and height, then BGRA pixels), converted by materials_check.py. Each step logs its pin state.
using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using NCWE.Core;
using NCWE.Render;
using NCWE.Formats;
using NCWE.Studio.Session;

namespace NCWE.Studio;

internal static partial class MaterialSheet
{
	private static string? Steps;

	private static readonly System.Collections.Generic.HashSet<ulong> StepsRan = new();

	private static bool _stepsRunning;

	private static GridLength? _outlinerHeight;

	private static void RunStepsOnce()
	{
		if (_stepsRunning || string.IsNullOrEmpty(Steps) || _facts.Count == 0 || _mesh == null || !StepsRan.Add(_mesh.Hash))
		{
			return;
		}
		_stepsRunning = true;
		string[] steps = Steps.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
		StudioLog.Info(Part, $"check steps: {steps.Length} on {_mesh?.Path}");
		RenderMenu.Later(() => Step(steps, 0), TimeSpan.FromSeconds(2));
	}

	private static void Step(string[] steps, int i)
	{
		if (i >= steps.Length)
		{
			_stepsRunning = false;
			StudioLog.Info(Part, "check steps done on " + _mesh?.Path);
			return;
		}
		string step = steps[i];
		(string verb, string arg) = step.IndexOf(':') is int c and > 0 ? (step[..c], step[(c + 1)..]) : (step, "");
		double next = 1.5;
		Guard("check step " + step, () =>
		{
			StudioSession? s = _m?.Session;
			switch (verb)
			{
				case "open":
					SlotFact? f = arg == "first" ? _facts.FirstOrDefault(x => x.Drawn) ?? _facts.FirstOrDefault() : int.TryParse(arg, out int n) ? _facts.FirstOrDefault(x => x.Index == n) : _facts.FirstOrDefault(x => x.Name == arg);
					if (f != null)
					{
						Open(f.Name);
					}
					break;
				case "close":
					Close(restore: true, focusRow: true);
					break;
				case "fold" when s != null:
					ToggleFold(s);
					break;
				case "focus":
					SlotFact? g = _facts.FirstOrDefault(x => x.Index.ToString() == arg);
					if (g != null && RowViews.TryGetValue(g.Name, out SlotRowView? v))
					{
						v.Root.Focus(FocusState.Keyboard);
					}
					break;
				case "scroll":
					double to = arg switch
					{
						"end" => _scroll!.ScrollableHeight,
						"top" => 0,
						_ when arg.StartsWith('+') || arg.StartsWith('-') => _scroll!.VerticalOffset + double.Parse(arg, System.Globalization.CultureInfo.InvariantCulture),
						_ => double.Parse(arg, System.Globalization.CultureInfo.InvariantCulture),
					};
					_scroll!.ChangeView(null, to, null, true);
					break;
				case "set" when s != null && _shown != null:
					// set:first=0.62 sets the first number value of the open project instance, as a commit of its field.
					string[] kv = arg.Split('=');
					ValueFact? vf = MaterialValues.Values(s, _shown.Chain.Levels, 0).FirstOrDefault(x => x.Value.Type == NCWE.Core.MaterialParameterType.Float && (kv[0] == "first" || x.Value.Name == kv[0]));
					if (vf != null && Editable(s, _shown))
					{
						var next = vf.Value with { Numbers = System.Collections.Immutable.ImmutableArray.Create(float.Parse(kv[1], System.Globalization.CultureInfo.InvariantCulture)) };
						string? refused = Commit(s, _shown, $"set {vf.Value.Name} {MaterialValues.Text(vf.Value)}→{kv[1]}", l => With(l, next));
						StudioLog.Info(Part, "check set: " + (refused ?? "committed"));
					}
					else
					{
						StudioLog.Warn(Part, "check set: no editable number value on the open sheet");
					}
					break;
				case "undo" when s != null:
					StudioLog.Info(Part, $"check undo of \"{MaterialStudio.Document(s).UndoName}\"");
					s.Undo();
					StudioLog.Info(Part, "check undo: " + string.Join(", ", (Current(s, _shown!)?.Material.Parameters ?? default).Select(x => x.Name + "=" + MaterialValues.Text(x))));
					break;
				case "picker" when s != null && _openSlot != null && RowViews.TryGetValue(_openSlot, out SlotRowView? pv):
					// picker:<tab>=<query>, tab 1 Project, 2 Bank, 3 This mesh, 4 Game.
					OpenPicker(s, pv);
					string[] tq = arg.Split('=', 2);
					RenderMenu.Later(() => Guard("check picker", () => _pickerDrive?.Invoke(int.Parse(tq[0]), tq.Length > 1 ? tq[1] : "")), TimeSpan.FromSeconds(0.5));
					break;
				case "pick-read":
					_pickerRead?.Invoke(int.Parse(arg));
					break;
				case "pick-close":
					_picker?.Hide();
					break;
				case "preview" when s != null && _facts.FirstOrDefault(x => x.Name == _openSlot) is { } shownSlot:
					Preview(s, shownSlot);
					next = 4;
					break;
				case "capture-dialog" when OpenDialog() is { } dialog:
					_ = CaptureElement(dialog, System.IO.Path.GetFileNameWithoutExtension(_mesh?.Path ?? "mesh") + "-" + arg);
					next = 2.5;
					break;
				case "dialog-close" when OpenDialog() is ContentDialog shownDialog:
					shownDialog.Hide();
					break;
				case "capture-popup" when _picker?.Content is FrameworkElement popup:
					_ = CaptureElement(popup, System.IO.Path.GetFileNameWithoutExtension(_mesh?.Path ?? "mesh") + "-" + arg);
					next = 2.5;
					break;
				case "outliner":
					// outliner:<px> shrinks the Outliner for a capture; outliner:restore gives back the height Studio
					// saved, so the shared setting is not changed by a check.
					var outliner = _m!.Bridge.Window.OutlinerRowDef;
					if (arg == "restore")
					{
						if (_outlinerHeight is { } saved)
						{
							outliner.Height = saved;
						}
					}
					else
					{
						_outlinerHeight ??= outliner.Height;
						outliner.Height = new GridLength(double.Parse(arg, System.Globalization.CultureInfo.InvariantCulture));
					}
					break;
				case "sidebar":
					// sidebar:<px>: Studio's sidebar at that width, for a check of the narrowest dock.
					_m!.Bridge.Window.SidebarColumn.Width = new GridLength(double.Parse(arg, System.Globalization.CultureInfo.InvariantCulture));
					break;
				case "slot-menu" when _openSlot != null && RowViews.TryGetValue(_openSlot, out SlotRowView? mv) && mv.More?.Flyout is FlyoutBase moreMenu:
					// slot-menu:<name> opens the open row's More menu and captures it.
					moreMenu.ShowAt(mv.More);
					RenderMenu.Later(() => Guard("check slot menu", () =>
					{
						foreach (var popup in Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(mv.More.XamlRoot))
						{
							if (popup.Child is FrameworkElement child)
							{
								_ = CaptureElement(child, System.IO.Path.GetFileNameWithoutExtension(_mesh?.Path ?? "mesh") + "-" + arg);
							}
						}
						RenderMenu.Later(moreMenu.Hide, TimeSpan.FromSeconds(1.5));
					}), TimeSpan.FromSeconds(1));
					next = 3.5;
					break;
				case "column":
					SetColumn(arg == "on");
					break;
				case "based" when s != null:
					Based(s);
					break;
				case "wait":
					next = double.Parse(arg, System.Globalization.CultureInfo.InvariantCulture);
					break;
				// The Library's Materials tab and the preview window.
				case "lib-open":
					LibraryPrefabs.ShowSource("materials");
					next = 3;
					break;
				case "lib-node" when MaterialLibrary.FirstPage is { } nodePage:
					nodePage.CheckNode(arg.Replace('/', '\\'));
					next = 3;
					break;
				case "lib-expand" when MaterialLibrary.FirstPage is { } expandPage:
					expandPage.CheckExpand(arg.Replace('/', '\\'));
					next = 3;
					break;
				case "lib-search" when MaterialLibrary.FirstPage is { } searchPage:
					searchPage.CheckSearch(arg);
					next = 3;
					break;
				case "lib-card" when MaterialLibrary.FirstPage is { } cardPage:
					cardPage.CheckCard(int.Parse(arg));
					next = 3;
					break;
				case "lib-list" when MaterialLibrary.FirstPage is { } listPage:
					listPage.CheckMode(arg != "cards");
					break;
				case "lib-apply" when MaterialLibrary.FirstPage is { } applyPage:
					applyPage.CheckApply();
					break;
				case "lib-window" when MaterialLibrary.FirstPage is { } windowPage:
					windowPage.CheckWindow();
					next = 4;
					break;
				case "preview-window" when s != null && _facts.FirstOrDefault(x => x.Name == _openSlot) is { } windowSlot:
					Preview(s, windowSlot);
					next = 4;
					break;
				case "preview-layer":
					MaterialPreviewWindow.CheckLayer(int.Parse(arg));
					next = 3;
					break;
				case "preview-shape":
					MaterialPreviewWindow.CheckShape(arg);
					next = 3;
					break;
				case "preview-light":
					MaterialPreviewWindow.CheckLight(arg);
					next = 3;
					break;
				case "preview-uv":
					MaterialPreviewWindow.CheckUv(float.Parse(arg, System.Globalization.CultureInfo.InvariantCulture));
					next = 3;
					break;
				case "capture-preview" when MaterialPreviewWindow.CheckRoot is { } previewRoot:
					_ = CaptureElement(previewRoot, System.IO.Path.GetFileNameWithoutExtension(_mesh?.Path ?? "mesh") + "-" + arg);
					next = 2.5;
					break;
				case "preview-close":
					MaterialPreviewWindow.CheckClose();
					break;
				case "capture-window":
					_ = Capture(System.IO.Path.GetFileNameWithoutExtension(_mesh?.Path ?? "mesh") + "-" + arg, window: true);
					next = 2.5;
					break;
				case "capture":
					_ = Capture(System.IO.Path.GetFileNameWithoutExtension(_mesh?.Path ?? "mesh") + "-" + arg);
					next = 2.5;
					break;
			}
			StudioLog.Info(Part, $"check step {step}: offset {_scroll!.VerticalOffset:0}/{_scroll.ScrollableHeight:0}, section top {SectionTop():0}, pinned {_pinned}, open {_openSlot ?? "none"}, rows box {Rows.ActualHeight:0}/{(double.IsInfinity(RowsScroll.MaxHeight) ? "all" : RowsScroll.MaxHeight.ToString("0"))}");
		});
		RenderMenu.Later(() => Step(steps, i + 1), TimeSpan.FromSeconds(next));
	}

	// Instance B based on project instance A based on the open slot's first game file, B put on the slot.
	// Logs the flattened chain, the hook state and a loop's refusal. Writes to the throwaway world only.
	private static void Based(StudioSession s)
	{
		if (_shown?.Chain.Levels.FirstOrDefault(l => l.Path != null && l.Error == null && !MaterialBases.IsProjectBase(l.Path)) is not { } game || _openSlot == null)
		{
			StudioLog.Warn(Part, "check based: no open slot with a game base");
			return;
		}
		var a = new NCWE.Core.ProjectMaterial(NCWE.Core.ProjectMaterial.NewId(), "lp_check_base", new NCWE.Core.CustomMaterial("lp_check_base") { Kind = NCWE.Core.CustomMaterialKind.Instance, BaseMaterial = game.Path });
		var b = new NCWE.Core.ProjectMaterial(NCWE.Core.ProjectMaterial.NewId(), "lp_check_on_base", new NCWE.Core.CustomMaterial("lp_check_on_base") { Kind = NCWE.Core.CustomMaterialKind.Instance, BaseMaterial = a.Id });
		_m!.Applied(s, MaterialStudio.ApplyMaterial(s, _ids, _openSlot, b.Id, new[] { a, b }));
		var materials = MaterialStudio.Document(s).Materials;
		NCWE.Core.CustomMaterial flat = MaterialBases.Flatten(materials, b.Material);
		StudioLog.Info(Part, $"check based: {b.Name} on {a.Name} on {game.Path}, flattened onto {flat.BaseMaterial}, hooks {(MaterialBases.Hooked ? "running" : "not seen")}, preview {(MaterialStudio.DefinitionSurface(s, b.Material) != null ? "drawn" : "none")}");
		var loop = materials.SetItem(a.Id, a with { Material = a.Material with { BaseMaterial = b.Id } });
		try
		{
			MaterialBases.Flatten(loop, b.Material);
			StudioLog.Error(Part, "check based: a loop was not refused");
		}
		catch (InvalidDataException ex)
		{
			StudioLog.Info(Part, "check based: loop refused: " + ex.Message);
		}
		StudioLog.Info(Part, $"check based: export gives {MaterialBases.ForExport(b).Material.BaseMaterial}");
	}

	// The ContentDialog Studio has open over the window (its material viewer), found among the open popups.
	private static UIElement? OpenDialog()
	{
		XamlRoot? root = ((Window)_m!.Bridge.Window).Content?.XamlRoot;
		var popups = root == null ? Array.Empty<Popup>() : VisualTreeHelper.GetOpenPopupsForXamlRoot(root).ToArray();
		StudioLog.Info(Part, $"check dialog: {popups.Length} open popup(s): {string.Join(", ", popups.Select(p => p.Child?.GetType().Name ?? "empty"))}");
		return popups.Select(p => p.Child).OfType<ContentDialog>().FirstOrDefault() ?? popups.LastOrDefault()?.Child;
	}

	private static async Task CaptureElement(UIElement element, string name)
	{
		try
		{
			var bitmap = new RenderTargetBitmap();
			await bitmap.RenderAsync(element);
			byte[] pixels = (await bitmap.GetPixelsAsync()).ToArray();
			string file = Path.Combine(Path.GetTempPath(), $"ncwe-materials-check-{name}.bgra");
			await using (FileStream stream = File.Create(file))
			{
				stream.Write(BitConverter.GetBytes(bitmap.PixelWidth));
				stream.Write(BitConverter.GetBytes(bitmap.PixelHeight));
				stream.Write(pixels);
			}
			StudioLog.Info(Part, $"check capture {name}: {bitmap.PixelWidth}x{bitmap.PixelHeight}");
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "check capture " + name + " failed", ex);
		}
	}

	private static async Task Capture(string name, bool window = false)
	{
		try
		{
			UIElement sidebar = window ? ((Window)_m!.Bridge.Window).Content : _m!.Bridge.Window.Sidebar;
			var bitmap = new RenderTargetBitmap();
			await bitmap.RenderAsync(sidebar);
			byte[] pixels = (await bitmap.GetPixelsAsync()).ToArray();
			string file = Path.Combine(Path.GetTempPath(), $"ncwe-materials-check-{name}.bgra");
			await using (FileStream stream = File.Create(file))
			{
				stream.Write(BitConverter.GetBytes(bitmap.PixelWidth));
				stream.Write(BitConverter.GetBytes(bitmap.PixelHeight));
				stream.Write(pixels);
			}
			StudioLog.Info(Part, $"check capture {name}: {bitmap.PixelWidth}x{bitmap.PixelHeight}");
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "check capture " + name + " failed", ex);
		}
	}
}
