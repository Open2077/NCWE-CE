// SPDX-License-Identifier: GPL-3.0-only
// The window state when a live session ends or its host leaves.
// Studio says both only in the status bar, a chat line and the Live tab, so a guest could go on editing a world
// that reaches no one. D shows it in three layers, each outliving the one above:
// - the card: a scrim over everything but the title bar, an amber frame around the 3D view (solid: ended, dashed:
//   host left), and B's card in the middle: band, cause line, what still works and what no longer does, the host and
//   who is still here, "Save as a file…" (Enter) and "Not now" (Esc). The card takes the keyboard only after 500 ms
//   without a key press, so a held fly key or a chat line is never caught.
// - the reminder: "Not now" leaves a pill under the 3D view's toolbar, inside the frame, until the world is saved.
// - the title bar: Studio's Collaborate button stays amber, "Not shared · unsaved", until the save; a click reopens
//   the card. The reminder's × hides the pill and the frame, never this button.
// Save as never overwrites the world open before the join: Studio keeps that file path when it joins
// (MainWindow.Collab DocumentReplaced -> ReplaceDocument(document, s.ProjectPath)), so at the event a path still equal
// to the one seen at the join is cleared, and Studio's own Ctrl+S then asks for a file too.
// Watch: MainWindow._live (LiveProject) every half second. Not shown when the user left or closed the session
// themselves, nor while Studio closes. Names read in NCWE-CE and checked in the 1.0.0 decompile: LiveProject.State,
// EndReason, IsOwner, You, Participants; MainWindow.Session, SaveAs (Task), OnSaveToCloud, UpdateLivePanel, Root,
// ViewportArea, FloatingToolbar, CollabButton, CollabIcon, CollabDot, CollabLabel; StudioSession.ProjectPath (private
// setter), Error, Document.IsDirty; NCWE.Studio.Viewport.CollabPresence.ColorOf.
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.System;
using Windows.UI;
using NCWE.Collab;
using NCWE.Collab.Client;
using NCWE.Core;
using NCWE.Render;
using NCWE.Studio.Session;

namespace NCWE.Studio;

public static partial class RenderMenu
{
	// LiveProject's reasons when the user ends the session: no window then.
	private static readonly string[] OwnEnds = { "You left the session.", "You closed the session." };

	private static readonly TimeSpan HostGrace = TimeSpan.FromSeconds(10), ArmDelay = TimeSpan.FromMilliseconds(500);

	// The colour tokens of this card (measured pairs).
	private static readonly Color Amber = C(0xFFB84D), AmberGround = C(0x2A2620), AmberHover = C(0x3A3324), BandInk = C(0x1B1C1F),
		CardGround = C(0x232428), CmdGround = C(0x1F2024), Hair = C(0x34363C), HairStrong = C(0x45484F), Ink = C(0xDADCE0), Ink2 = C(0x9A9DA4),
		Tile = C(0x2A2C31), TileHover = C(0x33363C), TilePress = C(0x3B3E45), Accent = C(0x3470B8), AccentHover = C(0x2B5F9E),
		AccentPress = C(0x224C80), Link = C(0x7FB0EA), Success = C(0x7FB069), Danger = C(0xE06C6C), DangerInk = C(0xEA8A8A),
		BadgeInk = C(0x06121A), EdgeDark = C(0x141518), Field = C(0x1A1B1E), White = C(0xFFFFFF),
		Transparent = Color.FromArgb(0, 0, 0, 0);

	private enum Unshared { None, Ended, HostLeft }

	private static LiveProject? _watchedLive, _handledLive;

	private static (Guid Account, string Name)? _host;

	private static DateTime _hostGoneAt = DateTime.MinValue, _closingAt = DateTime.MinValue, _lastKey = DateTime.MinValue, _eventAt;

	// The state the window is in, its cause and what the event saw.
	private static Unshared _state;

	private static string _reason = "", _sessionName = "", _sessionCode = "", _hostName = "";

	private static string? _pathAtJoin;

	private static bool _dirtySinceEvent, _armed, _hostBack;

	private static List<(Guid Account, string Name, string Role, bool You)> _present = new();

	// The layers.
	// Root's children, in this order on top of Studio: the scrim, the frame, the card.
	private static Grid? _overlay, _frameLayer, _cardHost;

	private const int ScrimZ = 1000, FrameZ = 1001, CardZ = 1002;

	private static FrameworkElement? _frame, _pill, _successPill;

	private static Button? _saveButton, _primaryButton;

	private static readonly List<UIElement> KeyCaps = new();

	private static TextBlock? _note;

	private static Brush? _collabBackground, _collabBorder;

	private static void AttachSessionWatch()
	{
		// Closing Studio disposes the session: that end is not one to report.
		_window!.Closed += (_, _) => _closingAt = DateTime.UtcNow;
		if (_studio!.Window.Root is { } root)
		{
			root.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler((_, _) =>
			{
				_lastKey = DateTime.UtcNow;
				ArmLater();
			}), true);
		}
		_studio.Window.CollabButton.Click += (_, _) => Guard("collaborate button", () =>
		{
			if (_state != Unshared.None && _overlay == null)
			{
				ShowCard();
			}
		});
		// Studio's live panel (UpdateLivePanel) repaints the Collaborate button when its live session starts, changes
		// (state, participants) or ends: a new dot brush each time, the label when its text changes. Those repaints
		// are the watch's events; Studio's own repaint (KeepTitleBar) does not count. The document's dirty dot
		// tells a save.
		_studio.Window.CollabDot.RegisterPropertyChangedCallback(Microsoft.UI.Xaml.Shapes.Shape.FillProperty, (_, _) => WatchLater());
		_studio.Window.CollabLabel.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) => WatchLater());
		_studio.Window.DirtyDot.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => WatchLater());
		WatchLater();
	}

	// True while Studio paints the Collaborate button itself.
	private static bool _painting;

	private static bool _watchPosted;

	// One watch at the next turn of the UI thread, however many repaints came before it.
	private static void WatchLater()
	{
		if (_painting || _watchPosted)
		{
			return;
		}
		_watchPosted = true;
		Later(() =>
		{
			_watchPosted = false;
			Guard("session watch", WatchSession);
		});
	}

	// The card's keys arm once no key has been pressed for ArmDelay: a one-shot delay, set again by each key.
	private static void ArmLater()
	{
		if (_overlay != null && !_armed)
		{
			Later(() => Guard("session card keys", ArmKeys), ArmDelay);
		}
	}

	private static Color C(uint rgb) => Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

	private static SolidColorBrush B(Color c) => new(c);

	private static StudioSession? CurrentSession() => _studio!.Window.Session;

	// ---- The watch --------------------------------------------------------------------------------------------

	private static void WatchSession()
	{
		LiveProject? live = _studio!.Window._live;
		if (_watchedLive != null && !ReferenceEquals(live, _watchedLive))
		{
			SessionGone(_watchedLive);
		}
		if (!ReferenceEquals(live, _watchedLive))
		{
			_watchedLive = live;
			_host = null;
			_hostGoneAt = DateTime.MinValue;
			if (live != null)
			{
				// A new session: the file path Studio keeps from the world open before it.
				_pathAtJoin = CurrentSession() is { } s ? s.ProjectPath : null;
			}
		}
		if (live != null)
		{
			if (live.State == LiveState.Ended)
			{
				SessionGone(live);
			}
			else if (live.State == LiveState.Live && !live.IsOwner)
			{
				WatchHost(live);
			}
		}
		WatchSave();
		KeepTitleBar();
	}

	private static void SessionGone(LiveProject live)
	{
		if (ReferenceEquals(live, _handledLive))
		{
			return;
		}
		_handledLive = live;
		string reason = live.EndReason ?? "Disconnected from the session.";
		if (OwnEnds.Contains(reason) || DateTime.UtcNow - _closingAt < TimeSpan.FromSeconds(30))
		{
			StudioLog.Info(Part, $"live session ended: {reason} (no window: the user's own leave or Studio closing)");
			Clear();
			return;
		}
		StudioLog.Info(Part, "live session ended: " + reason);
		ReadSession(live);
		Enter(Unshared.Ended, reason);
	}

	private static void WatchHost(LiveProject live)
	{
		var people = Participants(live);
		var owner = people.FirstOrDefault(p => p.Role == "owner");
		if (owner.Account != Guid.Empty)
		{
			bool returning = _host is { } h && h.Account == owner.Account && _state == Unshared.HostLeft;
			_host = (owner.Account, owner.Name);
			_hostGoneAt = DateTime.MinValue;
			if (returning)
			{
				StudioLog.Info(Part, $"host {owner.Name} is back in the live session");
				HostBack();
			}
			return;
		}
		if (_host is not { } host || _state == Unshared.HostLeft)
		{
			return;
		}
		if (_hostGoneAt == DateTime.MinValue)
		{
			_hostGoneAt = DateTime.UtcNow;
			// The host may come back within the grace: one look again once it has passed.
			Later(() => Guard("session watch", WatchSession), HostGrace + TimeSpan.FromMilliseconds(200));
			return;
		}
		if (DateTime.UtcNow - _hostGoneAt < HostGrace)
		{
			return;
		}
		StudioLog.Info(Part, $"host {host.Name} left the live session");
		ReadSession(live);
		_hostName = host.Name;
		Enter(Unshared.HostLeft, "");
	}

	private static List<(Guid Account, string Name, string Role, bool You)> Participants(LiveProject live)
	{
		Guid? you = live.You?.AccountId;
		var list = new List<(Guid, string, string, bool)>();
		foreach (ParticipantInfo p in live.Participants)
		{
			list.Add((p.AccountId, p.DisplayName ?? "?", p.Role ?? "", p.AccountId == you));
		}
		return list.OrderBy(p => p.Item3 == "owner" ? 0 : p.Item3 == "editor" ? 1 : 2).ThenBy(p => p.Item2, StringComparer.CurrentCultureIgnoreCase).ToList();
	}

	private static void ReadSession(LiveProject live)
	{
		_sessionName = live.Session?.Name ?? "";
		_sessionCode = live.Code ?? "";
		_present = Participants(live).Where(p => p.Role != "owner").ToList();
	}

	// The event: the stale path is cleared, then the card shows, unless the copy is already saved.
	private static void Enter(Unshared state, string reason)
	{
		Unshared before = _state;
		_state = state;
		_reason = reason;
		_eventAt = DateTime.Now;
		_hostBack = false;
		StudioSession? s = CurrentSession();
		string? path = s?.ProjectPath;
		bool dirty = s != null && s.Document.IsDirty;
		if (s != null && path != null && string.Equals(path, _pathAtJoin, StringComparison.OrdinalIgnoreCase))
		{
			s.ProjectPath = null;
			StudioLog.Info(Part, "project path of the world before the join cleared: Ctrl+S now asks for a file");
			path = null;
		}
		_dirtySinceEvent = dirty;
		if (state == Unshared.Ended && before == Unshared.None && path != null && !dirty)
		{
			// A copy saved after the host left, no edit since: nothing to ask.
			_state = Unshared.None;
			ShowSuccess(L.T("Session ended · your copy is saved"), System.IO.Path.GetFileName(path));
			return;
		}
		RemoveCard();
		RemovePill();
		ShowFrame();
		ShowCard();
	}

	// A save after the event (Ctrl+S, the card, the reminder, the cloud) ends the state.
	private static void WatchSave()
	{
		if (_state == Unshared.None || CurrentSession() is not { } s || s.Document is not { } doc)
		{
			return;
		}
		bool dirty = doc.IsDirty;
		if (dirty)
		{
			_dirtySinceEvent = true;
			return;
		}
		if (!_dirtySinceEvent)
		{
			return;
		}
		string? path = s.ProjectPath;
		StudioLog.Info(Part, "unshared copy saved: " + (path ?? "(no file path)"));
		bool host = _state == Unshared.HostLeft;
		Clear();
		ShowSuccess(L.F("Saved as {0}", path != null ? System.IO.Path.GetFileName(path) : L.T("a new version")),
			host ? L.T("· the session is still live") : path != null ? L.F("· in {0}", new DirectoryInfo(System.IO.Path.GetDirectoryName(path)!).Name) : "");
	}

	private static void HostBack()
	{
		if (_overlay != null)
		{
			_hostBack = true;
			_state = Unshared.None;
			RemoveFrame();
			RemoveCard();
			ShowCard();
			return;
		}
		Clear();
	}

	// Ends every layer and gives Studio its Collaborate button back.
	private static void Clear()
	{
		_state = Unshared.None;
		RemoveCard();
		RemovePill();
		RemoveFrame();
		RestoreTitleBar();
	}

	// ---- The card ---------------------------------------------------------------------------------------------

	private static void ShowCard()
	{
		Grid root = _studio!.Window.Root;
		RemoveCard();
		KeyCaps.Clear();
		_armed = false;
		ArmLater();
		var scrim = new Border { Background = B(Color.FromArgb(0xB8, 0x0B, 0x0C, 0x0E)) };
		// A stray click on the scrim must not dismiss a message about data.
		scrim.Tapped += (_, e) => e.Handled = true;
		var card = new Border
		{
			Width = 520,
			HorizontalAlignment = HorizontalAlignment.Center,
			VerticalAlignment = VerticalAlignment.Center,
			Background = B(CardGround),
			BorderBrush = B(HairStrong),
			BorderThickness = new Thickness(1),
			CornerRadius = new CornerRadius(8),
			Child = CardContent(),
		};
		_overlay = new Grid { Children = { scrim } };
		_cardHost = new Grid { Children = { card } };
		_cardHost.SizeChanged += (_, e) =>
		{
			card.MaxWidth = Math.Max(280, e.NewSize.Width - 48);
			card.MaxHeight = Math.Max(240, e.NewSize.Height - 40);
		};
		_cardHost.KeyDown += (_, e) => Guard("session card key", () =>
		{
			if (_armed && e.Key == VirtualKey.Escape)
			{
				e.Handled = true;
				if (_hostBack)
				{
					CloseHostBack();
				}
				else
				{
					NotNow();
				}
			}
		});
		// Under the title bar: the scrim, then the frame (ShowFrame), then the card.
		foreach ((Grid layer, int z) in new[] { (_overlay, ScrimZ), (_cardHost, CardZ) })
		{
			Grid.SetRow(layer, 1);
			Grid.SetRowSpan(layer, Math.Max(1, root.RowDefinitions.Count - 1));
			Canvas.SetZIndex(layer, z);
			root.Children.Add(layer);
		}
		StudioLog.Info(Part, $"popup open for a check: session card, {(_hostBack ? "host back" : _state.ToString())}");
	}

	private static UIElement CardContent()
	{
		var panel = new StackPanel();
		panel.Children.Add(Band());
		var body = new StackPanel { Padding = new Thickness(24, 14, 24, 16), Spacing = 12 };
		if (_hostBack)
		{
			body.Children.Add(Text(L.F("{0} rejoined. The session runs as before.", _hostName), 14, Ink));
		}
		else if (_state == Unshared.Ended)
		{
			body.Children.Add(Lead(ReasonText(_reason), Consequence(_reason)));
			body.Children.Add(Works(new[] { L.T("Editing this world, on this PC"), L.T("Saving and exporting it") },
				new[] { L.T("Your edits reaching the others"), L.T("Their edits, cameras and chat") }));
		}
		else
		{
			body.Children.Add(Lead(_present.Count <= 1 ? L.T("The session stays open, with only you in it.") : L.T("The session stays open for now."),
				L.T("It closes after a long idle time.")));
			body.Children.Add(People());
			body.Children.Add(Works(new[] { L.T("Editing together, live"), L.T("Chat, cameras and selections") },
				new[] { L.T("Choosing who edits, removing people") }));
		}
		var scroll = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
		panel.Children.Add(scroll);
		panel.Children.Add(Commands());
		return panel;
	}

	private static UIElement Band()
	{
		bool back = _hostBack, host = _state == Unshared.HostLeft;
		var grid = new Grid
		{
			Padding = new Thickness(24, host ? 18 : 14, 24, 14),
			ColumnSpacing = 12,
			Background = B(back ? Success : Amber),
			ColumnDefinitions = { new ColumnDefinition { Width = new GridLength(28) }, new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } },
		};
		var icon = new FontIcon { Glyph = back ? "\uE73E" : host ? "\uE716" : "\uF384", FontSize = 24, Foreground = B(BandInk), VerticalAlignment = VerticalAlignment.Top };
		Grid.SetRowSpan(icon, 3);
		grid.Children.Add(icon);
		var kicker = Text(back ? L.T("HOST BACK") : host ? L.T("HOST LEFT · STILL LIVE") : L.T("LIVE SESSION ENDED"), 12, BandInk, FontWeights.SemiBold);
		kicker.CharacterSpacing = 60;
		var time = new TextBlock { Text = _eventAt.ToString("HH:mm"), FontFamily = Font("MonoFont"), FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = B(BandInk) };
		var title = Text(back ? L.T("The host is back") : host ? L.T("Save a copy of your own") : L.T("Save your copy of this world"), 20, BandInk, FontWeights.SemiBold);
		title.Margin = new Thickness(0, 2, 0, 0);
		var sessionName = Text($"“{_sessionName}”", 13, BandInk, FontWeights.SemiBold);
		sessionName.MaxLines = 2;
		sessionName.TextTrimming = TextTrimming.CharacterEllipsis;
		ToolTipService.SetToolTip(sessionName, _sessionName);
		var code = new TextBlock { Text = _sessionCode, FontFamily = Font("MonoFont"), FontSize = 12, CharacterSpacing = 60, Foreground = B(BandInk), VerticalAlignment = VerticalAlignment.Bottom };
		var session = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 2, 0, 0), Children = { sessionName, code } };
		var lines = new StackPanel { Children = { new Grid { ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } }, Children = { kicker, At(time, 1) } }, title, session } };
		Grid.SetColumn(lines, 1);
		Grid.SetColumnSpan(lines, 2);
		grid.Children.Add(lines);
		if (!host || back)
		{
			return grid;
		}
		// Host left: a dashed top edge, as the dashed frame.
		var edge = new Rectangle { Height = 4, Fill = null, Stroke = B(AmberGround), StrokeThickness = 4, StrokeDashArray = new DoubleCollection { 3, 1.5 }, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(-24, -18, -24, 0) };
		Grid.SetColumnSpan(edge, 3);
		grid.Children.Add(edge);
		return grid;
	}

	private static FrameworkElement At(FrameworkElement e, int column)
	{
		Grid.SetColumn(e, column);
		return e;
	}

	private static TextBlock Text(string text, double size, Color color, Windows.UI.Text.FontWeight? weight = null) => new()
	{
		Text = text,
		FontSize = size,
		Foreground = B(color),
		FontWeight = weight ?? FontWeights.Normal,
		TextWrapping = TextWrapping.Wrap,
	};

	private static UIElement Lead(string line, string sub)
	{
		var panel = new StackPanel { Spacing = 3, Children = { Text(line, 14, Ink) } };
		if (sub.Length > 0)
		{
			panel.Children.Add(Text(sub, 13, Ink2));
		}
		return panel;
	}

	private static TextBlock Label(string text)
	{
		var label = Text(text, 11, Ink2, FontWeights.SemiBold);
		label.CharacterSpacing = 80;
		label.Margin = new Thickness(0, 0, 0, 6);
		return label;
	}

	private static UIElement Works(string[] yes, string[] no)
	{
		StackPanel List(string head, string[] items, string glyph, Color color)
		{
			var list = new StackPanel { Spacing = 5, Children = { Label(head) } };
			foreach (string item in items)
			{
				list.Children.Add(new Grid
				{
					ColumnSpacing = 6,
					ColumnDefinitions = { new ColumnDefinition { Width = new GridLength(16) }, new ColumnDefinition() },
					Children = { new FontIcon { Glyph = glyph, FontSize = 12, Foreground = B(color), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 3, 0, 0) }, At(Text(item, 13, Ink), 1) },
				});
			}
			return list;
		}
		return new Grid
		{
			ColumnSpacing = 16,
			ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition() },
			Children = { List(L.T("STILL WORKS"), yes, "\uE73E", Success), At(List(L.T("NO LONGER WORKS"), no, "\uE711", Danger), 1) },
		};
	}

	private static UIElement People()
	{
		var panel = new StackPanel();
		panel.Children.Add(Label(L.T("HOST")));
		Guid hostAccount = _host?.Account ?? Guid.Empty;
		panel.Children.Add(Person(hostAccount, _hostName, L.T("Left the session"), gone: true));
		var here = Label(L.F("STILL HERE · {0}", _present.Count));
		here.Margin = new Thickness(0, 10, 0, 6);
		panel.Children.Add(here);
		var grid = new Grid { ColumnSpacing = 16, RowSpacing = 6, ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition() } };
		for (int i = 0; i < _present.Count; i++)
		{
			var p = _present[i];
			if (i % 2 == 0)
			{
				grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
			}
			var person = Person(p.Account, p.You ? L.F("{0} (you)", p.Name) : p.Name, RoleName(p.Role), gone: false);
			Grid.SetRow(person, i / 2);
			Grid.SetColumn(person, i % 2);
			grid.Children.Add(person);
		}
		panel.Children.Add(grid);
		return panel;
	}

	private static FrameworkElement Person(Guid account, string name, string role, bool gone)
	{
		Color color = PresenceColor(account);
		var initial = new TextBlock { Text = name.Length > 0 ? name[..1].ToUpperInvariant() : "?", FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = B(gone ? color : BadgeInk), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
		FrameworkElement badge = gone
			? new Grid { Width = 24, Height = 24, Children = { new Ellipse { Stroke = B(color), StrokeThickness = 2, StrokeDashArray = new DoubleCollection { 2, 1.5 } }, initial } }
			: new Border { Width = 24, Height = 24, CornerRadius = new CornerRadius(12), Background = B(color), Child = initial };
		badge.VerticalAlignment = VerticalAlignment.Center;
		var text = new StackPanel { Children = { Text(name, 13, Ink), Text(role, 12, Ink2) } };
		return new Grid
		{
			ColumnSpacing = 9,
			ColumnDefinitions = { new ColumnDefinition { Width = new GridLength(24) }, new ColumnDefinition() },
			Children = { badge, At(text, 1) },
		};
	}

	// CollabPresence.ColorOf, as FillPeople casts it.
	private static Color PresenceColor(Guid account)
	{
		try
		{
			Vector4 v = NCWE.Studio.Viewport.CollabPresence.ColorOf(account.ToString("N"));
			return Color.FromArgb(255, (byte)(v.X * 255f), (byte)(v.Y * 255f), (byte)(v.Z * 255f));
		}
		catch (Exception ex)
		{
			StudioLog.Warn(Part, "participant colour not read: " + ex.Message);
		}
		return Ink2;
	}

	private static string RoleName(string role) => role switch
	{
		"owner" => L.T("Owner"),
		"editor" => L.T("Editor"),
		"viewer" => L.T("Viewer"),
		_ => role,
	};

	// LiveProject's end reasons, translated; another reason shows as Studio gave it.
	private static string ReasonText(string reason) => reason switch
	{
		"The owner closed the session." => L.T("The owner closed the session."),
		"The session closed after a long idle time." => L.T("The session closed after a long idle time."),
		"The session was closed." => L.T("The session was closed."),
		"The session no longer exists." => L.T("The session no longer exists."),
		"You were banned from the session." => L.T("You were banned from the session."),
		"Disconnected from the session." => L.T("Disconnected from the session."),
		"The connection ended." => L.T("The connection ended."),
		_ => reason,
	};

	private static string Consequence(string reason) => reason switch
	{
		"Disconnected from the session." => L.T("Joining again with its code replaces this world with the session's copy: save first."),
		_ when IsSignedOut(reason) => L.T("Saving to your cloud needs you signed in again."),
		_ => "",
	};

	private static bool IsSignedOut(string reason) => reason.Contains("sign in", StringComparison.OrdinalIgnoreCase) || reason.Contains("signed out", StringComparison.OrdinalIgnoreCase);

	private static UIElement Commands()
	{
		var panel = new StackPanel { Background = B(CmdGround), BorderBrush = B(Hair), BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(24, 14, 24, 14), Spacing = 10 };
		_note = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 13, Foreground = B(Ink), Visibility = Visibility.Collapsed };
		panel.Children.Add(new Border { Background = B(Field), CornerRadius = new CornerRadius(4), Padding = new Thickness(10, 6, 10, 6), Child = _note, Visibility = Visibility.Collapsed });
		var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
		Button save = CardButton("\uE792", L.T("Save as a file…"), "Enter", primary: !_hostBack);
		save.Click += (_, _) => Guard("session card save", () => _ = SaveCopyAsync());
		_saveButton = save;
		if (_hostBack)
		{
			Button close = CardButton(null, L.T("Close"), "Enter · Esc", primary: true);
			close.Click += (_, _) => Guard("session card close", CloseHostBack);
			actions.Children.Add(close);
			actions.Children.Add(save);
			_primaryButton = close;
			panel.Children.Add(actions);
			return panel;
		}
		Button notNow = CardButton(null, L.T("Not now"), "Esc", primary: false);
		notNow.Click += (_, _) => Guard("session card not now", NotNow);
		actions.Children.Add(save);
		actions.Children.Add(notNow);
		_primaryButton = save;
		panel.Children.Add(actions);
		var foot = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = B(Ink2) };
		foot.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = L.T("Not now keeps a reminder over the 3D view until you save. Ctrl+S saves as a new file, never over your previous world.") + " " });
		panel.Children.Add(foot);
		if (!IsSignedOut(_reason))
		{
			var cloud = new HyperlinkButton { Content = L.T("Save to my cloud instead"), FontSize = 12, Padding = new Thickness(0), Foreground = B(Link) };
			cloud.Click += (_, _) => Guard("session card cloud", () => _studio!.Window.OnSaveToCloud(_window!, new RoutedEventArgs()));
			panel.Children.Add(cloud);
		}
		return panel;
	}

	// C's buttons: Save in the accent, Not now in a tile, each with its key cap, shown once the keys are armed.
	private static Button CardButton(string? glyph, string text, string key, bool primary)
	{
		var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
		if (glyph != null)
		{
			content.Children.Add(new FontIcon { Glyph = glyph, FontSize = 13 });
		}
		content.Children.Add(new TextBlock { Text = text, FontSize = 13, FontWeight = primary ? FontWeights.SemiBold : FontWeights.Normal, VerticalAlignment = VerticalAlignment.Center });
		var cap = new Border
		{
			BorderBrush = primary ? B(Color.FromArgb(0x8C, 0xFF, 0xFF, 0xFF)) : B(HairStrong),
			BorderThickness = new Thickness(1),
			CornerRadius = new CornerRadius(3),
			Padding = new Thickness(4, 0, 4, 0),
			VerticalAlignment = VerticalAlignment.Center,
			Opacity = 0,
			Child = new TextBlock { Text = key, FontSize = 11, Foreground = primary ? B(White) : B(Ink2) },
		};
		KeyCaps.Add(cap);
		content.Children.Add(cap);
		var button = new Button { Content = content, Height = 32, Padding = new Thickness(12, 0, 12, 0), CornerRadius = new CornerRadius(4) };
		(Color rest, Color hover, Color press, Color ink) = primary ? (Accent, AccentHover, AccentPress, White) : (Tile, TileHover, TilePress, Ink);
		button.Resources["ButtonBackground"] = B(rest);
		button.Resources["ButtonBackgroundPointerOver"] = B(hover);
		button.Resources["ButtonBackgroundPressed"] = B(press);
		button.Resources["ButtonForeground"] = B(ink);
		button.Resources["ButtonForegroundPointerOver"] = B(ink);
		button.Resources["ButtonForegroundPressed"] = B(ink);
		button.Resources["ButtonBorderBrush"] = B(primary ? rest : HairStrong);
		button.Resources["ButtonBorderBrushPointerOver"] = B(primary ? hover : HairStrong);
		button.Resources["ButtonBorderBrushPressed"] = B(primary ? press : HairStrong);
		return button;
	}

	// The card takes the keyboard after 500 ms without a key press: until then keys go where they went.
	private static void ArmKeys()
	{
		if (_overlay == null || _armed || DateTime.UtcNow - _lastKey < ArmDelay)
		{
			return;
		}
		_armed = true;
		foreach (UIElement cap in KeyCaps)
		{
			cap.Opacity = 1;
		}
		_primaryButton?.Focus(FocusState.Keyboard);
	}

	private static async Task SaveCopyAsync()
	{
		StudioSession? s = CurrentSession();
		if (s == null)
		{
			return;
		}
		s.Error = "";
		await _studio!.Window.SaveAs();
		string error = s.Error ?? "";
		bool dirty = s.Document.IsDirty;
		if (error.Length > 0)
		{
			StudioLog.Warn(Part, "save of the unshared copy failed: " + error);
			ShowNote("\uE783", L.F("Not saved: {0}", error), DangerInk);
		}
		else if (dirty || s.ProjectPath == null)
		{
			StudioLog.Info(Part, "save of the unshared copy cancelled");
			ShowNote("\uE946", L.T("Not saved yet: the file window was closed without a name."), Ink2);
		}
		// A success is seen by WatchSave, which ends the state.
		WatchSave();
	}

	private static void ShowNote(string glyph, string text, Color color)
	{
		if (_note == null)
		{
			return;
		}
		_note.Text = text;
		_note.Visibility = Visibility.Visible;
		if (_note.Parent is Border box)
		{
			box.Visibility = Visibility.Visible;
			box.BorderBrush = B(color);
			box.BorderThickness = new Thickness(3, 0, 0, 0);
		}
		_saveButton?.Focus(FocusState.Keyboard);
	}

	private static void NotNow()
	{
		StudioLog.Info(Part, "session card: not now, the reminder stays");
		RemoveCard();
		ShowPill();
		FocusView();
	}

	private static void CloseHostBack()
	{
		_hostBack = false;
		RemoveCard();
		FocusView();
	}

	private static void FocusView()
	{
		if (_studio!.Window.ViewportFocus is Control view)
		{
			view.Focus(FocusState.Programmatic);
		}
	}

	private static void RemoveCard()
	{
		if (_overlay != null)
		{
			_studio!.Window.Root.Children.Remove(_overlay);
			_overlay = null;
		}
		if (_cardHost != null)
		{
			_studio!.Window.Root.Children.Remove(_cardHost);
			_cardHost = null;
		}
		_note = null;
		_saveButton = _primaryButton = null;
	}

	// ---- The frame and the reminder ----------------------------------------------------------------------------

	private static void ShowFrame()
	{
		Grid root = _studio!.Window.Root;
		var area = _studio.Window.ViewportArea;
		RemoveFrame();
		bool dashed = _state == Unshared.HostLeft;
		_frame = dashed
			? new Rectangle { Stroke = B(Amber), StrokeThickness = 3, StrokeDashArray = new DoubleCollection { 4, 2 } }
			: new Border { BorderBrush = B(Amber), BorderThickness = new Thickness(3), Child = new Border { BorderBrush = B(EdgeDark), BorderThickness = new Thickness(1) } };
		var canvas = new Canvas { IsHitTestVisible = false, Children = { _frame } };
		_frameLayer = new Grid { IsHitTestVisible = false, Children = { canvas } };
		Grid.SetRowSpan(_frameLayer, Math.Max(1, root.RowDefinitions.Count));
		Canvas.SetZIndex(_frameLayer, FrameZ);
		root.Children.Add(_frameLayer);
		void Place()
		{
			if (_frame == null || area.ActualWidth <= 0)
			{
				return;
			}
			var at = area.TransformToVisual(root).TransformPoint(new Windows.Foundation.Point(0, 0));
			Canvas.SetLeft(_frame, at.X);
			Canvas.SetTop(_frame, at.Y);
			_frame.Width = area.ActualWidth;
			_frame.Height = area.ActualHeight;
		}
		area.SizeChanged += (_, _) => Guard("session frame", Place);
		root.SizeChanged += (_, _) => Guard("session frame", Place);
		Place();
	}

	private static void RemoveFrame()
	{
		if (_frameLayer != null)
		{
			_studio!.Window.Root.Children.Remove(_frameLayer);
			_frameLayer = null;
			_frame = null;
		}
	}

	// The reminder: a pill centred under the floating toolbar, inside the frame, until the save.
	private static void ShowPill()
	{
		RemovePill();
		bool host = _state == Unshared.HostLeft;
		var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
		content.Children.Add(new FontIcon { Glyph = host ? "\uE716" : "\uF384", FontSize = 14, Foreground = B(Amber) });
		content.Children.Add(Text(host ? L.T("Host left · your copy is not saved") : L.T("Not shared · not saved"), 13, Ink, FontWeights.SemiBold));
		if (!host)
		{
			var sub = Text(L.F("Session ended at {0}", _eventAt.ToString("HH:mm")), 12, Ink2);
			sub.TextWrapping = TextWrapping.NoWrap;
			sub.VerticalAlignment = VerticalAlignment.Center;
			content.Children.Add(sub);
		}
		var save = new Button
		{
			Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { new FontIcon { Glyph = "\uE792", FontSize = 12 }, new TextBlock { Text = L.T("Save as a file…"), FontSize = 12.5, FontWeight = FontWeights.SemiBold } } },
			Height = 28,
			Padding = new Thickness(12, 0, 12, 0),
			CornerRadius = new CornerRadius(14),
		};
		save.Resources["ButtonBackground"] = B(Accent);
		save.Resources["ButtonBackgroundPointerOver"] = B(AccentHover);
		save.Resources["ButtonBackgroundPressed"] = B(AccentPress);
		save.Resources["ButtonForeground"] = save.Resources["ButtonForegroundPointerOver"] = save.Resources["ButtonForegroundPressed"] = B(White);
		save.Resources["ButtonBorderBrush"] = save.Resources["ButtonBorderBrushPointerOver"] = save.Resources["ButtonBorderBrushPressed"] = B(Transparent);
		save.Click += (_, _) => Guard("reminder save", () => _ = SaveCopyAsync());
		var hide = new Button { Content = new FontIcon { Glyph = "\uE711", FontSize = 10 }, Width = 28, Height = 28, Padding = new Thickness(0), CornerRadius = new CornerRadius(14), Background = B(Transparent), BorderThickness = new Thickness(0) };
		ToolTipService.SetToolTip(hide, L.T("Hide the reminder and the frame. The Collaborate button stays amber until you save."));
		hide.Click += (_, _) => Guard("reminder hide", () => { RemovePill(); RemoveFrame(); });
		content.Children.Add(save);
		content.Children.Add(hide);
		var pill = new Border
		{
			Background = B(AmberGround),
			BorderBrush = B(Amber),
			BorderThickness = new Thickness(1),
			CornerRadius = new CornerRadius(18),
			Height = 36,
			Padding = new Thickness(12, 0, 4, 0),
			HorizontalAlignment = HorizontalAlignment.Center,
			VerticalAlignment = VerticalAlignment.Top,
			Child = content,
		};
		ToolTipService.SetToolTip(pill, host ? L.F("{0} left the session", _hostName) : ReasonText(_reason));
		PlacePill(pill);
		_pill = pill;
	}

	private static void PlacePill(FrameworkElement pill)
	{
		var area = _studio!.Window.ViewportArea;
		double top = 12;
		// Under the floating toolbar when it sits at the top of the view.
		if (_studio.Window.FloatingToolbar is FrameworkElement toolbar && toolbar.ActualHeight > 0)
		{
			double bottom = toolbar.TransformToVisual(area).TransformPoint(new Windows.Foundation.Point(0, toolbar.ActualHeight)).Y;
			if (bottom < area.ActualHeight / 3)
			{
				top = bottom + 10;
			}
		}
		pill.Margin = new Thickness(40, top, 40, 0);
		Grid.SetRowSpan(pill, Math.Max(1, area.RowDefinitions.Count));
		Grid.SetColumnSpan(pill, Math.Max(1, area.ColumnDefinitions.Count));
		area.Children.Add(pill);
	}

	private static void RemovePill()
	{
		foreach (FrameworkElement? pill in new[] { _pill, _successPill })
		{
			if (pill?.Parent is Panel parent)
			{
				parent.Children.Remove(pill);
			}
		}
		_pill = _successPill = null;
	}

	// The success line: 6 s under the toolbar, then gone.
	private static void ShowSuccess(string title, string sub)
	{
		RemovePill();
		var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
		content.Children.Add(new FontIcon { Glyph = "\uE73E", FontSize = 14, Foreground = B(Success) });
		content.Children.Add(Text(title, 13, Ink, FontWeights.SemiBold));
		if (sub.Length > 0)
		{
			var line = Text(sub, 12, Ink2);
			line.VerticalAlignment = VerticalAlignment.Center;
			content.Children.Add(line);
		}
		var pill = new Border
		{
			Background = B(CardGround),
			BorderBrush = B(HairStrong),
			BorderThickness = new Thickness(1),
			CornerRadius = new CornerRadius(18),
			Height = 36,
			Padding = new Thickness(12, 0, 14, 0),
			HorizontalAlignment = HorizontalAlignment.Center,
			VerticalAlignment = VerticalAlignment.Top,
			IsHitTestVisible = false,
			Child = content,
		};
		PlacePill(pill);
		_successPill = pill;
		Later(() => Guard("success line", () =>
		{
			if (ReferenceEquals(_successPill, pill) && pill.Parent is Panel parent)
			{
				parent.Children.Remove(pill);
				_successPill = null;
			}
		}), TimeSpan.FromSeconds(6));
	}

	// ---- The title bar -----------------------------------------------------------------------------------------

	// Studio's UpdateLivePanel rewrites the Collaborate button on its own changes: the amber is set again each tick.
	private static void KeepTitleBar()
	{
		if (_state == Unshared.None)
		{
			return;
		}
		_painting = true;
		try
		{
			PaintTitleBar();
		}
		finally
		{
			_painting = false;
		}
	}

	private static void PaintTitleBar()
	{
		var button = _studio!.Window.CollabButton;
		_collabBackground ??= button.Background;
		_collabBorder ??= button.BorderBrush;
		button.Background = B(AmberGround);
		button.BorderBrush = B(Amber);
		button.BorderThickness = new Thickness(1);
		_studio.Window.CollabIcon.Foreground = B(Amber);
		var dot = _studio.Window.CollabDot;
		dot.Visibility = Visibility.Visible;
		dot.Fill = B(Amber);
		_studio.Window.CollabLabel.Text = _state == Unshared.HostLeft && _watchedLive != null
			? L.F("{0} · {1} · host left", _sessionCode, _present.Count)
			: L.T("Not shared · unsaved");
		ToolTipService.SetToolTip(button, L.F("{0} Click to see what to do.", _state == Unshared.HostLeft ? L.F("{0} left the session.", _hostName) : ReasonText(_reason)));
	}

	private static void RestoreTitleBar()
	{
		if (_collabBackground == null && _collabBorder == null)
		{
			return;
		}
		var button = _studio!.Window.CollabButton;
		button.Background = _collabBackground;
		button.BorderBrush = _collabBorder;
		button.BorderThickness = new Thickness(0);
		_collabBackground = _collabBorder = null;
		_studio.Window.CollabIcon.ClearValue(FontIcon.ForegroundProperty);
		_studio.Window.CollabIcon.Foreground = (Brush)Application.Current.Resources["TextSecondaryBrush"];
		Guard("live panel refresh", () => _studio.Window.UpdateLivePanel(true));
	}

	// ---- Checks by capture -------------------------------------------------------------------------------------

	// NCWE_MENU_OPEN=session-end|host-left: the card with sample content, for a check by capture.
	private static bool CheckSessionWindow(string? state)
	{
		if (state is not ("session-end" or "host-left"))
		{
			return false;
		}
		Later(() => Guard("session card check", () =>
		{
			_sessionName = "Night market blockout";
			_sessionCode = "K7Q-4PD";
			_hostName = "Alice Moreau";
			_host = (Guid.NewGuid(), _hostName);
			_present = new() { (Guid.NewGuid(), "Mira Okafor", "editor", false), (Guid.NewGuid(), "Sam Reyes", "editor", true), (Guid.NewGuid(), "Jo Tanaka", "editor", false) };
			_lastKey = DateTime.UtcNow;
			Enter(state == "host-left" ? Unshared.HostLeft : Unshared.Ended, "The owner closed the session.");
			KeepTitleBar();
		}), TimeSpan.FromSeconds(3));
		return true;
	}
}
