// SPDX-License-Identifier: GPL-3.0-only
// The stage of the Assets mode. While the mode is open the game world is not
// drawn (D3DRenderer.GameWorldOff, which also parks the streaming), a background takes the sky's place, and a grid
// and a floor that only shows the shadows it receives sit at z = 0. The light is a preset: Studio lights the scene
// with a key, a fill and a rim light that are not in the document (StageLights.cs) and cast shadows, Day
// The renderer values the stage changes are kept on entry and put back on exit, so the World finds its own render
// again. The render menu's View mode, Effects and Performance buttons save the user's menu state: they are
// The stage settings last for the Studio session: going back to the World and returning finds them unchanged.
using System;
using System.Linq;
using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using StudioLog = NCWE.Core.StudioLog;
using NCWE.Core;
using NCWE.Render;

namespace NCWE.Studio;

public static partial class RenderMenu
{
	internal static partial class AssetsMode
	{
		internal enum StageLight { Studio, Day, Neutral }

		// One background: two sRGB colours, top and bottom of the view; equal colours give a flat ground.
		private sealed record Backdrop(string Key, string Name, Color Top, Color Bottom);

		private static Backdrop[] Backdrops() => new Backdrop[]
		{
			new("grey", L.T("Grey"), Rgb(61, 61, 61), Rgb(61, 61, 61)),
			new("black", L.T("Black"), Rgb(8, 8, 9), Rgb(8, 8, 9)),
			new("blue_grey", L.T("Blue-grey"), Rgb(112, 130, 154), Rgb(38, 44, 54)),
			new("dark", L.T("Dark"), Rgb(12, 14, 18), Rgb(12, 14, 18)),
			new("green", L.T("Green"), Rgb(0, 177, 64), Rgb(0, 177, 64)),
			new("magenta", L.T("Magenta"), Rgb(255, 0, 255), Rgb(255, 0, 255)),
		};

		private const string CustomKey = "custom";

		private static string _backdrop = "grey";

		private static Color _custom = Rgb(61, 61, 61);

		private static bool _grid = true, _floorShadow = true;

		private static StageLight _light = StageLight.Studio;

		// The renderer as the World left it.
		private sealed record RenderBefore(bool WorldOff, Vector3 Top, Vector3 Bottom, bool AmbientSet, Vector3 Ambient, float AmbientStrength,
			bool Grid, bool FloorShadow, bool WorldLight, float? Hour, bool Shadows, bool SunShadows);

		private static RenderBefore? _before;

		private static DropDownButton? _sceneButton;

		private static Action? _refreshPopup;

		internal static string BackdropKey => _backdrop;

		internal static StageLight Light => _light;

		private static Color Rgb(byte r, byte g, byte b) => Color.FromArgb(255, r, g, b);

		private static float Linear(byte c)
		{
			float s = c / 255f;
			return s <= 0.04045f ? s / 12.92f : MathF.Pow((s + 0.055f) / 1.055f, 2.4f);
		}

		private static Vector3 Linear(Color c) => new(Linear(c.R), Linear(c.G), Linear(c.B));

		private static (Color Top, Color Bottom) BackdropColours()
		{
			Backdrop? b = Backdrops().FirstOrDefault(x => x.Key == _backdrop);
			return b == null ? (_custom, _custom) : (b.Top, b.Bottom);
		}

		private static void EnterStage()
		{
			_before = new RenderBefore(D3DRenderer.GameWorldOff, D3DRenderer.BackgroundTop, D3DRenderer.BackgroundBottom, D3DRenderer.AmbientSet,
				D3DRenderer.AmbientColor, D3DRenderer.AmbientStrength, D3DRenderer.Grid, D3DRenderer.FloorShadow, D3DRenderer.WorldLight, D3DRenderer.Hour, D3DRenderer.Shadows, D3DRenderer.SunShadows);
			ApplyStage();
			SetRenderMenuButtons(false);
			StartPanel();
			UpdateFigure();
			if (_sceneButton != null)
			{
				_sceneButton.Visibility = Visibility.Visible;
			}
			StudioLog.Info(Part, $"stage on: background {_backdrop}, grid {_grid}, floor shadow {_floorShadow}, light {_light}");
		}

		private static void LeaveStage()
		{
			if (_before is { } b)
			{
				D3DRenderer.GameWorldOff = b.WorldOff;
				D3DRenderer.BackgroundTop = b.Top;
				D3DRenderer.BackgroundBottom = b.Bottom;
				D3DRenderer.AmbientSet = b.AmbientSet;
				D3DRenderer.AmbientColor = b.Ambient;
				D3DRenderer.AmbientStrength = b.AmbientStrength;
				D3DRenderer.Grid = b.Grid;
				D3DRenderer.FloorShadow = b.FloorShadow;
				D3DRenderer.WorldLight = b.WorldLight;
				D3DRenderer.Hour = b.Hour;
				D3DRenderer.Shadows = b.Shadows;
				D3DRenderer.SunShadows = b.SunShadows;
				StageLights.Clear();
				D3DRenderer.Touch();
				StudioLog.Info(Part, $"stage off: game world {(b.WorldOff ? "off" : "on")}, world light {(b.WorldLight ? "on" : "off")}, hour {(b.Hour?.ToString("0.##") ?? "none")} back");
			}
			_before = null;
			SetRenderMenuButtons(true);
			StopPanel();
			if (_sceneButton != null)
			{
				_sceneButton.Flyout?.Hide();
				_sceneButton.Visibility = Visibility.Collapsed;
			}
		}

		private static void ApplyStage()
		{
			(Color top, Color bottom) = BackdropColours();
			D3DRenderer.GameWorldOff = true;
			D3DRenderer.BackgroundTop = Linear(top);
			D3DRenderer.BackgroundBottom = Linear(bottom);
			D3DRenderer.Grid = _grid;
			D3DRenderer.FloorShadow = _floorShadow;
			// An hour decides day and night over the world light switch: the stage's light is the preset's alone.
			D3DRenderer.Hour = null;
			switch (_light)
			{
				case StageLight.Studio:
					D3DRenderer.WorldLight = false;
					D3DRenderer.AmbientSet = true;
					D3DRenderer.AmbientColor = Vector3.One;
					D3DRenderer.AmbientStrength = 0.05f;
					D3DRenderer.Shadows = true;
					StageLights.Set(StudioRig());
					break;
				case StageLight.Neutral:
					D3DRenderer.WorldLight = false;
					D3DRenderer.AmbientSet = true;
					D3DRenderer.AmbientColor = Vector3.One;
					D3DRenderer.AmbientStrength = 0.6f;
					D3DRenderer.Shadows = true;
					StageLights.Set(NeutralRig());
					break;
				default:
					D3DRenderer.WorldLight = true;
					D3DRenderer.AmbientSet = false;
					// The sun's shadow map draws the floor shadow under Day, whatever the World's render menu says.
					D3DRenderer.SunShadows = true;
					StageLights.Clear();
					break;
			}
			D3DRenderer.Touch();
		}

		// Key 40° up and 40° to the left of the default view (heading 35°), fill low on its right at a quarter of the
		// key, rim behind at half: all aimed at a point 1 m above the origin, 6 m away.
		private static StageLights.Light[] StudioRig() => new[]
		{
			RigLight(-95f, 40f, new Vector3(1f, 0.96f, 0.9f) * 24f),
			RigLight(-15f, 15f, new Vector3(0.85f, 0.9f, 1f) * 6f),
			RigLight(125f, 35f, new Vector3(1f, 1f, 1f) * 12f),
		};

		// The Studio key at a tenth of its power, from high above (65°), on the key's side: the ambient lights, this one only grounds
		// the object with its shadow.
		private static StageLights.Light[] NeutralRig() => new[] { RigLight(-95f, 65f, new Vector3(1f, 1f, 1f) * 2.4f) };

		// A light 6 m from a point 1 m above the origin, at an azimuth and elevation in degrees (game space).
		private static StageLights.Light RigLight(float azimuth, float elevation, Vector3 colour)
		{
			var target = new Vector3(0f, 0f, 1f);
			float a = azimuth * MathF.PI / 180f, e = elevation * MathF.PI / 180f;
			return new StageLights.Light(target + 6f * new Vector3(MathF.Cos(e) * MathF.Cos(a), MathF.Cos(e) * MathF.Sin(a), MathF.Sin(e)), colour, 25f);
		}

		private static void SetRenderMenuButtons(bool shown)
		{
			foreach (DropDownButton? b in new[] { _viewButton, _fxButton, _perfButton })
			{
				if (b != null)
				{
					b.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
				}
			}
		}

		// The values an MCP call (view_settings assets_scene) or the popover sets. Each applies at once when the mode
		// is open, and is kept for the next visit when it is not.
		internal static void SetStage(string? backdrop = null, Color? custom = null, bool? grid = null, bool? floorShadow = null, StageLight? light = null,
			bool? figure = null, string? figureCharacter = null)
		{
			if (custom is { } c)
			{
				_custom = c;
				_backdrop = CustomKey;
			}
			if (backdrop != null)
			{
				_backdrop = backdrop == CustomKey || Backdrops().Any(b => b.Key == backdrop) ? backdrop : throw new ArgumentException($"unknown background \"{backdrop}\"");
			}
			_grid = grid ?? _grid;
			_floorShadow = floorShadow ?? _floorShadow;
			_light = light ?? _light;
			if (figureCharacter != null)
			{
				_figureCharacter = Figures.Any(f => f.Key == figureCharacter) ? figureCharacter : throw new ArgumentException($"unknown figure \"{figureCharacter}\"");
			}
			_figure = figure ?? _figure;
			if (IsOpen)
			{
				ApplyStage();
				UpdateFigure();
			}
			_refreshPopup?.Invoke();
		}

		// The check driver's "stage key=value" (AssetsMode.StartCheck): background=<key or #rrggbb>, grid=on|off,
		// shadow=on|off, light=studio|day|neutral, light_shadows=on|off (the renderer's light shadows, to test them apart),
		// view_mode=<render menu mode id> (not saved).
		private static void RunStageCommand(string args)
		{
			foreach (string pair in args.Split(' ', StringSplitOptions.RemoveEmptyEntries))
			{
				string[] kv = pair.Split('=', 2);
				string value = kv.Length > 1 ? kv[1] : "";
				switch (kv[0])
				{
					case "background" when value.StartsWith('#') && value.Length == 7:
						SetStage(custom: Rgb(Convert.ToByte(value[1..3], 16), Convert.ToByte(value[3..5], 16), Convert.ToByte(value[5..7], 16)));
						break;
					case "background":
						SetStage(backdrop: value);
						break;
					case "grid":
						SetStage(grid: value == "on");
						break;
					case "shadow":
						SetStage(floorShadow: value == "on");
						break;
					case "light":
						SetStage(light: Enum.Parse<StageLight>(value, ignoreCase: true));
						break;
					case "view_mode":
						SetMode(Modes.First(m => m.Id == value), save: false);
						break;
					case "light_shadows":
						D3DRenderer.Shadows = value == "on";
						D3DRenderer.Touch();
						break;
					default:
						throw new ArgumentException($"unknown stage setting \"{pair}\"");
				}
			}
		}

		private static string DescribeStage() => string.Create(System.Globalization.CultureInfo.InvariantCulture,
			$"stage background {_backdrop}, grid {_grid}, shadow {_floorShadow}, light {_light}, figure {_figure} {_figureCharacter} {_figureId ?? "none"}; renderer world off {D3DRenderer.GameWorldOff}, " +
			$"top {D3DRenderer.BackgroundTop:0.000}, bottom {D3DRenderer.BackgroundBottom:0.000}, grid {D3DRenderer.Grid}, floor shadow {D3DRenderer.FloorShadow}, " +
			$"world light {D3DRenderer.WorldLight}, ambient {(D3DRenderer.AmbientSet ? $"{D3DRenderer.AmbientColor:0.00} x {D3DRenderer.AmbientStrength:0.00}" : "unset")}, " +
			$"hour {(D3DRenderer.Hour?.ToString("0.##") ?? "none")}, shadows {D3DRenderer.Shadows}, sun shadows {D3DRenderer.SunShadows} maps {D3DRenderer.SunMapsDrawn}, stage lights {StageLights.Count} appended {StageLights.Appended}, " +
			$"lights kept {D3DRenderer.LightsKept} of {D3DRenderer.LightsSeen}, shadowed lights {D3DRenderer.LastShadowLights}, render menu buttons {(_fxButton?.Visibility == Visibility.Collapsed ? "hidden" : "shown")}");

		private static void AddSceneButton()
		{
			if (_perfButton?.Parent is not Panel toolbar)
			{
				StudioLog.Warn(Part, "the render menu's Performance button has no panel: the Assets mode's Scene button is not added");
				return;
			}
			_sceneButton = Button("", new TextBlock { Text = L.T("Scene") }, Popup(ScenePopupBody()), L.T("Assets scene: background, floor and light"));
			_sceneButton.Visibility = Visibility.Collapsed;
			toolbar.Children.Insert(toolbar.Children.IndexOf(_perfButton) + 1, _sceneButton);
		}

		private static UIElement ScenePopupBody()
		{
			var swatches = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 8, 0, 4) };
			var swatchButtons = new (string Key, Button Button)[Backdrops().Length + 1];
			int i = 0;
			foreach (Backdrop b in Backdrops())
			{
				Button s = Swatch(b.Name, b.Top, b.Bottom);
				string key = b.Key;
				s.Click += (_, _) => Guard("assets background", () => SetStage(backdrop: key));
				swatches.Children.Add(s);
				swatchButtons[i++] = (key, s);
			}
			var picker = new ColorPicker { IsAlphaEnabled = false, IsMoreButtonVisible = false, Color = _custom };
			picker.ColorChanged += (_, e) => Guard("assets custom background", () => SetStage(custom: e.NewColor));
			Button customButton = Swatch(L.T("Colour of your choice"), _custom, _custom);
			customButton.Content = new FontIcon { Glyph = "", FontSize = 12 };
			customButton.Flyout = new Flyout { Content = picker, Placement = FlyoutPlacementMode.Bottom };
			swatches.Children.Add(customButton);
			swatchButtons[i] = (CustomKey, customButton);

			var grid = Switch();
			grid.IsOn = _grid;
			grid.Toggled += (_, _) => Guard("assets grid", () => SetStage(grid: grid.IsOn));
			var figure = Switch();
			figure.IsOn = _figure;
			figure.Toggled += (_, _) => Guard("assets scale figure", () => SetStage(figure: figure.IsOn));
			var character = new ComboBox { MinWidth = 170, ItemsSource = Figures.Select(f => f.Name).ToList(), SelectedIndex = Math.Max(0, Array.FindIndex(Figures, f => f.Key == _figureCharacter)) };
			character.SelectionChanged += (_, _) => Guard("assets scale figure character", () =>
			{
				if (character.SelectedIndex >= 0 && Figures[character.SelectedIndex].Key != _figureCharacter)
				{
					SetStage(figureCharacter: Figures[character.SelectedIndex].Key);
				}
			});
			var shadow = Switch();
			shadow.IsOn = _floorShadow;
			shadow.Toggled += (_, _) => Guard("assets floor shadow", () => SetStage(floorShadow: shadow.IsOn));

			Button studio = LightChoice(L.T("Studio"), L.T("Three lights around the scene: key, fill and rim, with shadows"));
			Button day = LightChoice(L.T("Day"), L.T("Studio's sun, as in the World"));
			Button neutral = LightChoice(L.T("Neutral"), L.T("An even white light and a weak one from above, no sun"));
			studio.Click += (_, _) => Guard("assets light studio", () => SetStage(light: StageLight.Studio));
			day.Click += (_, _) => Guard("assets light day", () => SetStage(light: StageLight.Day));
			neutral.Click += (_, _) => Guard("assets light neutral", () => SetStage(light: StageLight.Neutral));
			var lights = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 8, 0, 4), Children = { studio, day, neutral } };

			_refreshPopup = () =>
			{
				foreach ((string key, Button button) in swatchButtons)
				{
					button.BorderBrush = key == _backdrop ? Brush("AccentBrush") : Brush("HairlineBrush");
					button.BorderThickness = new Thickness(key == _backdrop ? 2 : 1);
				}
				if (customButton.Background is SolidColorBrush fill)
				{
					fill.Color = _custom;
				}
				grid.IsOn = _grid;
				shadow.IsOn = _floorShadow;
				figure.IsOn = _figure;
				character.IsEnabled = _figure;
				character.SelectedIndex = Math.Max(0, Array.FindIndex(Figures, f => f.Key == _figureCharacter));
				Chosen(studio, _light == StageLight.Studio);
				Chosen(day, _light == StageLight.Day);
				Chosen(neutral, _light == StageLight.Neutral);
			};
			_refreshPopup();

			return new StackPanel
			{
				MinWidth = 300,
				Children =
				{
					Section(L.T("Background")),
					swatches,
					Section(L.T("Floor")),
					Row("", L.T("Grid"), grid),
					Row("", L.T("Shadow on the floor"), shadow),
					Row("\uE77B", L.T("Scale figure"), figure),
					Row(null, L.T("Character"), character, indent: true),
					Section(L.T("Light")),
					lights,
				},
			};
		}

		private static Button Swatch(string name, Color top, Color bottom)
		{
			var b = new Button
			{
				Width = 32,
				Height = 26,
				Padding = new Thickness(0),
				CornerRadius = new CornerRadius(4),
				Background = top == bottom
					? new SolidColorBrush(top)
					: new LinearGradientBrush { StartPoint = new Windows.Foundation.Point(0, 0), EndPoint = new Windows.Foundation.Point(0, 1), GradientStops = { new GradientStop { Color = top, Offset = 0 }, new GradientStop { Color = bottom, Offset = 1 } } },
			};
			ToolTipService.SetToolTip(b, name);
			Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(b, name);
			return b;
		}

		private static Button LightChoice(string label, string tip)
		{
			var b = new Button { Content = label, Height = 28, FontSize = 12, Padding = new Thickness(12, 0, 12, 0), CornerRadius = new CornerRadius(3) };
			ToolTipService.SetToolTip(b, tip);
			return b;
		}

		private static void Chosen(Button b, bool chosen)
		{
			b.BorderBrush = chosen ? Brush("AccentBrush") : Brush("HairlineBrush");
			b.BorderThickness = new Thickness(chosen ? 2 : 1);
			b.FontWeight = chosen ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
		}
	}
}
