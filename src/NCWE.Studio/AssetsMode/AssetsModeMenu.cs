// SPDX-License-Identifier: GPL-3.0-only
// The Assets mode, an empty scene to look at assets without the game world.
// A fourth item of Studio's mode flyout (World, VFX, Animation). The mode keeps the whole World interface and swaps
// the session's document for a scratch one: StudioSession.ReplaceDocument(doc, null), as Studio's NewProject does.
// The assets are that document's added placements, so the outliner, inspector, gizmo, undo and the MCP tools work
// on them unchanged, and none of them reaches the user's project or its export. Leaving the mode puts the user's
// document, file path and camera back. The stage (background, grid, floor, light) is in AssetsStage.cs.
// Studio's close runs StudioSession.ShutdownAsync, which autosaves the live document and saves the camera as
// "Last position", from its AppWindow.Closing handler. The mode catches WM_CLOSE in a subclass of the main window,
// which runs before WinUI raises Closing, and restores the user's document there. The scratch document has a fixed
// project id, and its recovery file is deleted when the mode closes and at launch.
// Names read in the 1.0.0 decompile: MainWindow.ModeButton (DropDownButton), ModeText, ModeGlyph, ModeWorldItem,
// ModeVfxItem, ModeAnimationItem, VfxOpen, AnimationOpen, SetVfxOpen, SetAnimationOpen, UpdateModeButton, Live,
// Session; StudioSession.Document, ProjectPath, Index, Camera, Status, RecoveryDirectory, BuildDocument,
// ReplaceDocument.
using System;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NCWE.Core;
using StudioLog = NCWE.Core.StudioLog;
using NCWE.Render;
using NCWE.Studio.Session;

namespace NCWE.Studio;

public static partial class RenderMenu
{
	internal static partial class AssetsMode
	{
		private const string Part = "assets";

		private const string Glyph = "";

		// The scratch document's project id: one recovery file name to clean, never a user project's.
		private static readonly Guid SceneId = new("6a3f1c2e-76a0-4d1b-9e52-a55e75000076");

		private static StudioBridge? _studio;

		private static RadioMenuFlyoutItem? _item;

		private static EditorDocument? _userDocument, _scratch;

		private static string? _userPath;

		private static string[] _userSelection = Array.Empty<string>();

		private static (Vector3 Eye, float Yaw, float Pitch)? _userCamera, _sceneCamera;

		private static bool _restyling;

		internal static bool IsOpen { get; private set; }

		// False until RenderMenu.Attach has called AttachAssets and it succeeded.
		internal static bool Attached => _item != null;

		internal static void Attach(StudioBridge studio, Window window)
		{
			_studio = studio;
			DropDownButton modeButton = studio.Window.ModeButton;
			MenuFlyout flyout = modeButton.Flyout as MenuFlyout ?? throw new InvalidOperationException("ModeButton has no MenuFlyout");
			RadioMenuFlyoutItem world = studio.Window.ModeWorldItem;
			RadioMenuFlyoutItem animation = studio.Window.ModeAnimationItem;
			_item = new RadioMenuFlyoutItem
			{
				Text = L.T("Assets"),
				GroupName = world.GroupName,
				Icon = new FontIcon { Glyph = Glyph },
			};
			ToolTipService.SetToolTip(_item, L.T("An empty scene to look at assets, without the game world"));
			_item.Click += (_, _) => Guard("assets mode open", () => Open());
			int at = flyout.Items.IndexOf(animation);
			flyout.Items.Insert(at < 0 ? flyout.Items.Count : at + 1, _item);
			// The other modes close this one. Studio's own handler has run when this one does.
			world.Click += (_, _) => Guard("assets mode close (world)", () => Close());
			studio.Window.ModeVfxItem.Click += (_, _) => Guard("assets mode close (vfx)", () => Close());
			animation.Click += (_, _) => Guard("assets mode close (animation)", () => Close());
			// Studio's UpdateModeButton writes World back while the mode is open: say Assets again.
			TextBlock modeText = studio.Window.ModeText;
			modeText.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) => Guard("assets mode label", Restyle));
			WatchClose(window);
			Guard("assets scene button", AddSceneButton);
			Guard("assets size panel", AddPanel);
			Guard("assets preferences", AttachPrefs);
			DeleteRecovery();
			StudioLog.Info(Part, "assets mode attached to the mode flyout");
			if (Environment.GetEnvironmentVariable("NCWE_ASSETS_CHECK") is { Length: > 0 } commands)
			{
				StartCheck(commands, window);
			}
		}

		// NCWE_ASSETS_CHECK=<file>: a check driver writes one command per line ("open", "close", "state");
		// each new line runs once, and its result is logged as "assets check: <command> ...". The driver closes
		// Studio as a user would (WM_CLOSE), which goes through AppWindow.Closing.
		private static void StartCheck(string file, Window window)
		{
			int done = 0;
			string full = Path.GetFullPath(file);
			// The driver appends lines: a change of the file queues one read on the UI thread, no timer.
			var watcher = new FileSystemWatcher(Path.GetDirectoryName(full)!, Path.GetFileName(full)) { NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size };
			// The UI thread's context, taken when a change comes (none yet while the render menu attaches).
			void Post() => (LightChecks.Ui ?? System.Threading.SynchronizationContext.Current)?.Post(_ => Run(), null);
			watcher.Changed += (_, _) => Post();
			watcher.Created += (_, _) => Post();
			watcher.EnableRaisingEvents = true;
			_checkWatcher = watcher;
			void Run() => Guard("assets check", () =>
			{
				if (!File.Exists(file))
				{
					return;
				}
				string[] lines;
				try
				{
					lines = File.ReadAllLines(file);
				}
				catch (IOException)
				{
					// The driver is still writing: its next write raises Changed again.
					return;
				}
				for (; done < lines.Length; done++)
				{
					string command = lines[done].Trim();
					switch (command)
					{
						case "open":
							StudioLog.Info(Part, $"assets check: open #{done + 1} -> {Open()}; {Describe()}");
							break;
						case "close":
							Close();
							StudioLog.Info(Part, $"assets check: close #{done + 1}; {Describe()}");
							break;
						case "state":
							StudioLog.Info(Part, $"assets check: state #{done + 1}; {Describe()}");
							break;
						case "popup":
							_sceneButton?.Flyout?.ShowAt(_sceneButton);
							StudioLog.Info(Part, $"assets check: popup #{done + 1}; scene button {(_sceneButton?.Visibility == Visibility.Visible ? "shown" : "hidden")}");
							break;
						case "panel":
							RefreshPanel();
							StudioLog.Info(Part, $"assets check: panel #{done + 1}; {DescribePanel()}");
							break;
						case "row on":
						case "row off":
							SetRow(command == "row on");
							StudioLog.Info(Part, $"assets check: {command} #{done + 1}; row {InRow}");
							break;
						case "popup off":
							_sceneButton?.Flyout?.Hide();
							StudioLog.Info(Part, $"assets check: popup off #{done + 1}");
							break;
						case var c when c.StartsWith("stage ", StringComparison.Ordinal):
							RunStageCommand(c[6..]);
							StudioLog.Info(Part, $"assets check: stage #{done + 1} {c[6..]}; {DescribeStage()}");
							break;
					}
				}
			});
			Post();
		}

		private static FileSystemWatcher? _checkWatcher;

		private static string Describe()
		{
			StudioSession? session = Session();
			if (session == null)
			{
				return "no session";
			}
			EditorDocument doc = session.Document;
			SceneCamera camera = session.Camera;
			return $"{DescribeStage()}; open {IsOpen}, document \"{doc.Project.Name}\" id {doc.Project.Id:N}, added {doc.Project.Changes.Added.Count}, " +
				$"modified {doc.Project.Changes.Modified.Count}, dirty {doc.IsDirty}, path {session.ProjectPath ?? "none"}, " +
				$"mode label \"{_studio!.Window.ModeText.Text}\", eye {camera.Eye}, game index {session.Index != null}";
		}

		// Studio's AppWindow.Closing handler cancels the close and starts RequestClose, whose ShutdownAsync autosaves the
		// live document. Taking that handler out and adding it back by reflection does not reorder it: the projection
		// of window.AppWindow keeps its own handler list, and Studio's ran first and twice. WM_CLOSE reaches a
		// subclass of the main window before WinUI raises Closing, for the close button, Alt+F4 and a close message.
		private static readonly AssetsSubclassProc CloseWatch = OnMainWindowMessage;

		private const uint WmClose = 0x0010;

		private const nint CloseWatchId = 0x4E43;

		private static void WatchClose(Window window)
		{
			nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
			if (!SetWindowSubclass(hwnd, CloseWatch, CloseWatchId, 0))
			{
				StudioLog.Warn(Part, "main window subclass refused: closing Studio with the Assets mode open leaves the scene's recovery file");
			}
		}

		private static nint OnMainWindowMessage(nint hwnd, uint msg, nint w, nint l, nint id, nint data)
		{
			if (msg == WmClose && IsOpen)
			{
				StudioLog.Info(Part, "window closing, assets mode open: the user's world goes back first");
				Guard("assets mode close (window)", () => Close());
			}
			return DefSubclassProc(hwnd, msg, w, l);
		}

		private delegate nint AssetsSubclassProc(nint hwnd, uint msg, nint w, nint l, nint id, nint data);

		[DllImport("comctl32.dll")]
		private static extern bool SetWindowSubclass(nint hwnd, AssetsSubclassProc proc, nint id, nint data);

		[DllImport("comctl32.dll")]
		private static extern nint DefSubclassProc(nint hwnd, uint msg, nint w, nint l);

		private static StudioSession? Session() => _studio!.Window.Session;

		private static void SetStatus(StudioSession session, string text)
		{
			session.Status = text;
			if (_studio!.Window.StatusText is { } status)
			{
				status.Text = text;
			}
		}

		internal static bool Open()
		{
			if (IsOpen)
			{
				Restyle();
				return true;
			}
			StudioSession? session = Session();
			if (session == null)
			{
				Refuse(null, "no session yet");
				return false;
			}
			if (session.Index == null)
			{
				Refuse(session, L.T("Open the game first: the Assets mode draws the game's assets."));
				return false;
			}
			if (_studio!.Window.Live != null)
			{
				Refuse(session, L.T("Leave the live session first: the Assets mode replaces the world you are editing for a while."));
				return false;
			}
			if (_studio.Window.VfxOpen)
			{
				_studio.Window.SetVfxOpen(false);
			}
			if (_studio.Window.AnimationOpen)
			{
				_studio.Window.SetAnimationOpen(false);
			}
			SceneCamera camera = session.Camera;
			_userDocument = session.Document;
			_userPath = session.ProjectPath;
			_userCamera = (camera.Eye, camera.Yaw, camera.Pitch);
			_userSelection = session.SelectedIds.ToArray();
			// The user's unsaved edits reach their recovery file now: the periodic autosave sees only the scene
			// while the mode is open.
			session.TryAutosave();
			if (_scratch == null)
			{
				ProjectData project = ProjectData.Create(L.T("Assets scene")) with { Id = SceneId };
				_scratch = (EditorDocument)session.BuildDocument(project)!;
			}
			session.ReplaceDocument(_scratch, null);
			IsOpen = true;
			Guard("assets stage on", EnterStage);
			if (_sceneCamera is { } back)
			{
				SetCamera(camera, back);
			}
			else
			{
				FrameOrigin(camera);
			}
			Restyle();
			SetStatus(session, L.T("Assets mode: an empty scene of its own. Nothing here enters your world or its export. World (top left) goes back."));
			StudioLog.Info(Part, $"assets mode open: user world \"{_userDocument.Project.Name}\" kept aside, path {(_userPath ?? "none")}");
			return true;
		}

		internal static void Close(bool quiet = false)
		{
			if (!IsOpen)
			{
				return;
			}
			StudioSession? session = Session();
			IsOpen = false;
			Guard("assets stage off", LeaveStage);
			if (session != null && _userDocument != null)
			{
				SceneCamera camera = session.Camera;
				_scratch = session.Document;
				_sceneCamera = (camera.Eye, camera.Yaw, camera.Pitch);
				session.ReplaceDocument(_userDocument, _userPath);
				if (_userCamera is { } user)
				{
					SetCamera(camera, user);
				}
				if (_userSelection.Length > 0)
				{
					session.SelectMany(_userSelection, false);
				}
				if (!quiet)
				{
					SetStatus(session, L.T("Back to the world."));
				}
				StudioLog.Info(Part, $"assets mode closed: user world \"{_userDocument.Project.Name}\" back, path {(_userPath ?? "none")}");
			}
			_userDocument = null;
			_userPath = null;
			DeleteRecovery();
			if (_item != null)
			{
				_item.IsChecked = false;
			}
			if (!quiet)
			{
				_studio!.Window.UpdateModeButton();
			}
		}

		private static void SetCamera(SceneCamera camera, (Vector3 Eye, float Yaw, float Pitch) view)
		{
			camera.Yaw = view.Yaw;
			camera.Pitch = view.Pitch;
			camera.SetEye(view.Eye);
		}

		// The scene's centre is the game's origin: a 4 m box around it, seen as the asset preview sees an asset.
		private static void FrameOrigin(SceneCamera camera)
		{
			camera.Yaw = 35f * MathF.PI / 180f;
			camera.Pitch = 22f * MathF.PI / 180f;
			Vector3 centre = Coordinates.GameToView(new Vector3(0f, 0f, 1f));
			camera.Frame(new Bounds3(centre - new Vector3(2f), centre + new Vector3(2f)));
		}

		private static void Restyle()
		{
			if (!IsOpen || _restyling || _studio == null)
			{
				return;
			}
			_restyling = true;
			try
			{
				_studio.Window.ModeText.Text = L.T("Assets");
				_studio.Window.ModeGlyph.Glyph = Glyph;
				_studio.Window.ModeWorldItem.IsChecked = false;
				_item!.IsChecked = true;
			}
			finally
			{
				_restyling = false;
			}
		}

		internal static void RefuseProjectAction(string action)
		{
			if (Session() is { } session)
			{
				SetStatus(session, L.T("Go back to the World first (top left): saving, opening, exporting and collaborating act on your world, not on the Assets scene."));
			}
			StudioLog.Info(Part, $"\"{action}\" refused while the assets mode is open");
		}

		private static void Refuse(StudioSession? session, string why)
		{
			if (session != null)
			{
				SetStatus(session, why);
			}
			if (_item != null)
			{
				_item.IsChecked = false;
			}
			_studio?.Window.UpdateModeButton();
			StudioLog.Warn(Part, "assets mode not opened: " + why);
		}

		// StudioSession.RecoveryDirectory is StudioSettings.StateDirectory\Recovery; at launch there is no session yet.
		private static void DeleteRecovery()
		{
			string state = StudioSettings.StateDirectory;
			string file = Path.Combine(state, "Recovery", SceneId.ToString("N") + ".ncwe.json");
			foreach (string path in new[] { file, file + ".bak" }.Where(File.Exists))
			{
				File.Delete(path);
				StudioLog.Info(Part, "assets scene recovery file deleted: " + path);
			}
		}
	}

	private static void AttachAssets()
	{
		Guard("assets mode attach", () => AssetsMode.Attach(_studio!, _window!));
	}

	// Called at the start of Studio's project actions (save, save as, open, new, home, export, install, collaborate),
	// through RenderMenu.AssetsAllowsProjectAction: false while the mode is open, and the status bar says to go back to the world.
	// The action then does nothing, so it never writes or replaces the scratch scene, and never runs on the user's
	// world behind the user's back.
	public static bool AssetsAllowsProjectAction(string action)
	{
		if (!AssetsMode.IsOpen)
		{
			return true;
		}
		Guard("assets mode refuses " + action, () => AssetsMode.RefuseProjectAction(action));
		return false;
	}

	// For a view_settings key "assets_mode": opens or closes the mode as its flyout item does.
	// Returns whether the mode is open afterwards; a refusal (no game, live session) says why in the status bar.
	public static bool SetAssetsMode(bool open)
	{
		if (!AssetsMode.Attached)
		{
			StudioLog.Warn("assets", $"assets mode set {open} ignored: the mode is not attached to Studio's mode flyout in this build");
			return false;
		}
		bool result = AssetsMode.IsOpen;
		Guard("assets mode set " + open, () =>
		{
			if (open)
			{
				AssetsMode.Open();
			}
			else
			{
				AssetsMode.Close();
			}
			result = AssetsMode.IsOpen;
		});
		return result;
	}

	public static bool AssetsModeOpen => AssetsMode.IsOpen;

	private static readonly string[] ProjectOps =
	{
		"api.project.new", "api.project.open", "api.project.save", "api.project.import", "api.project.export",
		"api.project.rename",
	};

	// Called at the start of Automation.ExecuteApi by an an MCP call that saves, opens, replaces or exports
	// the project fails while the mode is open, with the reason, instead of acting on the scratch scene.
	public static void AssetsCheckAutomation(string op)
	{
		if (AssetsMode.IsOpen && Array.IndexOf(ProjectOps, op) >= 0)
		{
			StudioLog.Info("assets", $"MCP \"{op}\" refused while the assets mode is open");
			throw new InvalidOperationException("The Assets mode is open: go back to the world first (assets_mode open:false), then " + op + ".");
		}
	}
}
