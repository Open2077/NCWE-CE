// SPDX-License-Identifier: GPL-3.0-only
// The in-app console. A button at the end
// of Studio's status bar shows the errors and warnings since the last Clear, red while an error is unseen; it
// opens the Output log above the bar, like Unreal's Output Log drawer: the StudioLog lines (the last
// 2000 and each new one) and Studio's own exceptions (exceptions.log, this run's only), with filters by level
// and by part, a search, repeats grouped, Copy, Clear and the log file.
// Budget: closed, a new line costs two counters and nothing on the UI thread but the badge's 1 s check;
// open, new lines wait in a queue that the UI drains 4 times a second. Studio's exceptions.log is read once
// a second on a pool thread, only past what was read.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using NCWE.Core;
using NCWE.Render;

namespace NCWE.Studio;

public static partial class RenderMenu
{
	private static LogConsole? _console;

	internal static DropDownButton? ConsoleButton => _console?.Button;

	internal static void ApplyConsoleFilters() => Safe("console filters", () => _console?.ApplyFilters());

	// Studio's status bar is a Grid (StatusText, CameraText, SceneText, FpsText): the console's button takes a
	// new last column.
	private static void AttachConsole()
	{
		var fps = _studio!.Window.FpsText;
		if (fps.Parent is not Grid bar)
		{
			StudioLog.Warn(Part, "console not attached: the status bar is not a grid");
			return;
		}
		_console = new LogConsole();
		bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		Grid.SetColumn(_console.Button, bar.ColumnDefinitions.Count - 1);
		bar.Children.Add(_console.Button);
		_statusBar = bar;
		_statusDrops = new[] { _studio.Window.SceneText, _studio.Window.CameraText, fps };
		bar.SizeChanged += (_, _) => Safe("status bar fit", FitStatusBar);
		StudioLog.Info(Part, "console attached to the status bar");
	}

	private static Grid? _statusBar;

	// Studio's texts of the status bar the log button outranks, the first one hidden first.
	private static TextBlock[] _statusDrops = Array.Empty<TextBlock>();

	private static readonly Dictionary<TextBlock, double> _statusWidths = new();

	// The status bar's Auto columns keep their full width and the last one leaves the window first: on a
	// narrow window that was the log button, its error count with it. Studio's scene, camera and frame rate
	// texts give way instead, in that order, and come back when the window has the room again.
	private static void FitStatusBar()
	{
		if (_statusBar == null || _console == null || _statusBar.ActualWidth <= 0)
		{
			return;
		}
		foreach (TextBlock t in _statusDrops.Where(t => t.Visibility == Visibility.Visible))
		{
			t.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
			_statusWidths[t] = t.DesiredSize.Width;
		}
		_console.Button.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
		// The status line keeps room for a short message; padding and column spacing as Studio sets them.
		double room = _statusBar.ActualWidth - _statusBar.Padding.Left - _statusBar.Padding.Right - 160 - _console.Button.DesiredSize.Width;
		double need = _statusDrops.Sum(t => (_statusWidths.TryGetValue(t, out double w) ? w : 0) + _statusBar.ColumnSpacing) + _statusBar.ColumnSpacing;
		foreach (TextBlock t in _statusDrops)
		{
			bool show = need <= room;
			Visibility v = show ? Visibility.Visible : Visibility.Collapsed;
			if (t.Visibility != v)
			{
				t.Visibility = v;
			}
			if (!show)
			{
				need -= (_statusWidths.TryGetValue(t, out double w) ? w : 0) + _statusBar.ColumnSpacing;
			}
		}
	}

	// One line of the console: a StudioLog line or a Studio exception, with its repeats when grouped.
	private sealed class LogRow
	{
		public DateTime At;

		public required string Level;

		public required string Part;

		public required string Message;

		public string? Detail;

		public int Count = 1;

		public string Key => Level + "|" + Part + "|" + Message;
	}

	private readonly record struct LogLine(DateTime At, string Level, string Part, string Message, string? Detail);

	private sealed class LogConsole
	{
		private const int Keep = 4000;

		public readonly DropDownButton Button;

		private readonly TextBlock _errorText = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };

		private readonly TextBlock _warnText = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };

		private readonly FontIcon _errorIcon = new() { Glyph = "\uEA39", FontSize = 12 };

		private readonly FontIcon _warnIcon = new() { Glyph = "\uE7BA", FontSize = 12 };

		// Since the last Clear; written from any thread.
		private int _errors, _warnings, _infos;

		// An error the user has not seen: the button stays red until the log opens.
		private int _unseen;

		private volatile bool _open;

		private readonly ConcurrentQueue<LogLine> _pending = new();

		private readonly List<LogLine> _studioLines = new();

		private readonly object _studioGate = new();

		private long _studioOffset;

		private readonly DateTime _runStart = Process.GetCurrentProcess().StartTime;

		// One read of Studio's exceptions.log: now, then 300 ms after the file last changed (a debounce).
		private Timer? _tail;

		private FileSystemWatcher? _watch;

		// The UI thread, where lines and counts go; and whether a post is already on its way.
		private readonly SynchronizationContext? _ui = SynchronizationContext.Current;

		private int _posted;

		private DateTime _clearedAt = DateTime.MinValue;

		// The view: every line kept (oldest first), the rows shown, and the grouped rows by their key.
		private readonly List<LogLine> _lines = new();

		private readonly ObservableCollection<LogRow> _rows = new();

		private readonly Dictionary<string, LogRow> _grouped = new();

		private readonly ListView _list;

		private readonly ToggleButton _showErrors, _showWarnings, _showInfos, _group;

		private readonly ComboBox _parts;

		private readonly TextBox _search;

		private readonly Grid _body;

		private readonly Flyout _flyout;

		// Below this list width the message moves under the time, level and part (Fill).
		private const double NarrowRows = 560;

		private bool _narrow;

		public LogConsole()
		{
			_showErrors = Filter("\uEA39", L.T("Errors"), _s.ConsoleErrors);
			_showWarnings = Filter("\uE7BA", L.T("Warnings"), _s.ConsoleWarnings);
			_showInfos = Filter("\uE946", L.T("Info"), _s.ConsoleInfos);
			// The filters open as the Preferences window saved them (System > Console).
			_group = new ToggleButton { Content = L.T("Collapse"), IsChecked = _s.ConsoleCollapse, FontSize = 12, Padding = new Thickness(10, 4, 10, 5) };
			ToolTipService.SetToolTip(_group, L.T("The same line again joins its first row, with a count and the time of its last."));
			_parts = new ComboBox { FontSize = 12, MinWidth = 140, Items = { L.T("All parts") }, SelectedIndex = 0 };
			_search = new TextBox { PlaceholderText = L.T("Search"), FontSize = 12, Width = 220 };
			var copy = Tool("\uE8C8", L.T("Copy"), L.T("Copy the selected lines, or every line shown"));
			var clear = Tool("\uE74D", L.T("Clear"), L.T("Hide the lines so far and set the counts back to zero. The log file keeps them."));
			var file = Tool("\uE8A5", L.T("Log file"), L.T("Open Studio's log file (studio.log)"));
			_list = new ListView
			{
				SelectionMode = ListViewSelectionMode.Extended,
				ItemsSource = _rows,
				ItemTemplate = (DataTemplate)XamlReader.Load(RowTemplate),
				IsItemClickEnabled = false,
				// A terminal's ground, and rows that appear and move without animation.
				Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 12, 12, 12)),
				ItemContainerTransitions = new Microsoft.UI.Xaml.Media.Animation.TransitionCollection(),
				Padding = new Thickness(0, 4, 0, 4),
			};
			_list.ContainerContentChanging += (_, e) => Safe("console row", () => Fill(e));
			_list.SizeChanged += (_, e) => Safe("console rows width", () =>
			{
				bool narrow = e.NewSize.Width < NarrowRows;
				if (narrow != _narrow)
				{
					_narrow = narrow;
					Rebuild();
				}
			});
			// Three groups that wrap whole while they fit, the level filters first: a narrow popup or dock
			// moves the later groups to new rows instead of cutting the errors off.
			var tools = new FlowPanel
			{
				Spacing = 14,
				AlignRight = true,
				Children =
				{
					new FlowPanel { Children = { _showErrors, _showWarnings, _showInfos } },
					new FlowPanel { Children = { _parts, _search } },
					new FlowPanel { Children = { _group, copy, clear, file } },
				},
			};
			var title = new TextBlock { Text = L.T("Output log"), FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
			var head = new Grid
			{
				ColumnSpacing = 16,
				RowSpacing = 8,
				ColumnDefinitions = { new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition() },
				RowDefinitions = { new RowDefinition { Height = GridLength.Auto }, new RowDefinition { Height = GridLength.Auto } },
			};
			Grid.SetColumn(tools, 1);
			head.Children.Add(title);
			head.Children.Add(tools);
			// Under the title, at the full width, once the room beside it is too narrow for the filters.
			head.SizeChanged += (_, e) => Safe("console head", () =>
			{
				bool under = e.NewSize.Width < 620;
				Grid.SetRow(tools, under ? 1 : 0);
				Grid.SetColumn(tools, under ? 0 : 1);
				Grid.SetColumnSpan(tools, under ? 2 : 1);
				tools.AlignRight = !under;
				tools.InvalidateArrange();
			});
			_body = new Grid { RowSpacing = 8, RowDefinitions = { new RowDefinition { Height = GridLength.Auto }, new RowDefinition() } };
			Grid.SetRow(_list, 1);
			_body.Children.Add(head);
			_body.Children.Add(_list);

			var style = new Style(typeof(FlyoutPresenter));
			style.Setters.Add(new Setter(FrameworkElement.MaxWidthProperty, double.PositiveInfinity));
			style.Setters.Add(new Setter(FrameworkElement.MaxHeightProperty, double.PositiveInfinity));
			style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(16, 14, 16, 12)));
			style.Setters.Add(new Setter(Control.BackgroundProperty, PopupGround()));
			_flyout = new Flyout { Content = _body, Placement = FlyoutPlacementMode.TopEdgeAlignedRight, FlyoutPresenterStyle = style, ShouldConstrainToRootBounds = true };
			_flyout.Opening += (_, _) => Safe("console open", Opening);
			_flyout.Closed += (_, _) => Safe("console close", Closing);

			Button = new DropDownButton
			{
				Flyout = _flyout,
				Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, Children = { new FontIcon { Glyph = "\uE756", FontSize = 12 }, new TextBlock { Text = L.T("Output log"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center }, _errorIcon, _errorText, _warnIcon, _warnText } },
			};
			StyleButton(Button, L.T("Output log: Studio's own lines and exceptions"));
			Button.Height = 22;

			_showErrors.Click += (_, _) => Safe("console filter", Filtered);
			_showWarnings.Click += (_, _) => Safe("console filter", Filtered);
			_showInfos.Click += (_, _) => Safe("console filter", Filtered);
			_group.Click += (_, _) => Safe("console grouping", Filtered);
			_parts.SelectionChanged += (_, _) => Safe("console part", Rebuild);
			_search.TextChanged += (_, _) => Safe("console search", Rebuild);
			copy.Click += (_, _) => Safe("console copy", Copy);
			clear.Click += (_, _) => Safe("console clear", Clear);
			file.Click += (_, _) => Safe("console log file", () => Process.Start(new ProcessStartInfo(StudioLog.Path) { UseShellExecute = true }));

			// The lines written before the console existed count too.
			foreach (StudioLog.Entry e in StudioLog.Snapshot())
			{
				Count(e.Level);
			}
			StudioLog.Written += OnWritten;
			_tail = new Timer(_ => ReadStudio(), null, 0, Timeout.Infinite);
			WatchStudio();
			Badge();
		}

		// ---- Lines in --------------------------------------------------------------------------------

		private void OnWritten(StudioLog.Entry e)
		{
			Count(e.Level);
			if (_open)
			{
				_pending.Enqueue(new LogLine(e.At, e.Level, e.Part, e.Message, null));
			}
			Kick();
		}

		// A new line or count reaches the UI thread in one post, however many lines came meanwhile.
		private void Kick()
		{
			if (_ui == null || Interlocked.Exchange(ref _posted, 1) == 1)
			{
				return;
			}
			_ui.Post(_ =>
			{
				Volatile.Write(ref _posted, 0);
				// Studio closing: its controls are going away, and a line written then is not shown.
				if (DateTime.UtcNow - _closingAt < TimeSpan.FromSeconds(30))
				{
					return;
				}
				Safe("console lines", () =>
				{
					if (_open)
					{
						Drain();
					}
					if (Badge())
					{
						FitStatusBar();
					}
				});
			}, null);
		}

		// Studio's exceptions.log is read again when it changes, 300 ms after its last write.
		private void WatchStudio()
		{
			string dir = Path.GetDirectoryName(StudioLog.Path)!;
			_watch = new FileSystemWatcher(dir, "exceptions.log") { NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName };
			FileSystemEventHandler again = (_, _) => _tail?.Change(300, Timeout.Infinite);
			_watch.Changed += again;
			_watch.Created += again;
			_watch.EnableRaisingEvents = true;
		}

		private void Count(string level)
		{
			switch (level)
			{
				case "ERR":
					Interlocked.Increment(ref _errors);
					Interlocked.Exchange(ref _unseen, 1);
					break;
				case "WRN":
					Interlocked.Increment(ref _warnings);
					break;
				default:
					Interlocked.Increment(ref _infos);
					break;
			}
		}

		// Studio's exceptions.log: "yyyy-MM-dd HH:mm:ss.fff thread N", the exception's line, its stack
		// ("   at ..."); and "HH:mm:ss.fff Heartbeat: ..." for memory. Only this run's lines are kept.
		private int _reading;

		private void ReadStudio()
		{
			// One read at a time: a slow disk must not stack the timer's calls.
			if (Interlocked.Exchange(ref _reading, 1) == 1)
			{
				return;
			}
			try
			{
				string path = Path.Combine(Path.GetDirectoryName(StudioLog.Path)!, "exceptions.log");
				var info = new FileInfo(path);
				if (!info.Exists || info.Length <= _studioOffset)
				{
					_studioOffset = Math.Min(_studioOffset, info.Exists ? info.Length : 0);
					return;
				}
				string text;
				using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
				{
					stream.Seek(_studioOffset, SeekOrigin.Begin);
					using var reader = new StreamReader(stream, Encoding.UTF8);
					text = reader.ReadToEnd();
				}
				// Only whole lines: a record still being written waits for the next read.
				int end = text.LastIndexOf('\n');
				if (end < 0)
				{
					return;
				}
				_studioOffset += Encoding.UTF8.GetByteCount(text.AsSpan(0, end + 1));
				bool any = false;
				foreach (LogLine line in ParseStudio(text[..(end + 1)]))
				{
					if (line.At < _runStart)
					{
						continue;
					}
					Count(line.Level);
					lock (_studioGate)
					{
						_studioLines.Add(line);
						if (_studioLines.Count > Keep)
						{
							_studioLines.RemoveRange(0, _studioLines.Count - Keep);
						}
					}
					if (_open)
					{
						_pending.Enqueue(line);
					}
					any = true;
				}
				if (any)
				{
					Kick();
				}
			}
			catch (Exception ex)
			{
				StudioLog.Error(Part, "console: Studio's exceptions.log not read", ex);
				_watch?.Dispose();
				_watch = null;
				_tail?.Dispose();
				_tail = null;
			}
			finally
			{
				Volatile.Write(ref _reading, 0);
			}
		}

		private static IEnumerable<LogLine> ParseStudio(string text)
		{
			DateTime? at = null;
			string? message = null;
			var stack = new StringBuilder();
			foreach (string raw in text.Split('\n'))
			{
				string line = raw.TrimEnd('\r');
				if (line.Length >= 23 && DateTime.TryParseExact(line[..23], "yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime header))
				{
					if (at != null && message != null)
					{
						yield return new LogLine(at.Value, "ERR", "studio", message, stack.ToString().TrimEnd());
					}
					(at, message) = (header, null);
					stack.Clear();
				}
				else if (line.Length > 13 && line[12] == ' ' && line.AsSpan(13).StartsWith("Heartbeat: ") && TimeSpan.TryParseExact(line[..12], @"hh\:mm\:ss\.fff", CultureInfo.InvariantCulture, out TimeSpan time))
				{
					yield return new LogLine(DateTime.Today + time, "INF", "memory", line[24..], null);
				}
				else if (at != null && message == null && line.Length > 0)
				{
					message = line;
				}
				else if (at != null && line.Length > 0)
				{
					stack.AppendLine(line.Trim());
				}
			}
			if (at != null && message != null)
			{
				yield return new LogLine(at.Value, "ERR", "studio", message, stack.ToString().TrimEnd());
			}
		}

		// ---- The badge -------------------------------------------------------------------------------

		private int _shownErrors = -1, _shownWarnings = -1, _shownUnseen = -1, _shownInfos = -1;

		// True when the counts shown changed.
		private bool Badge()
		{
			int errors = Volatile.Read(ref _errors), warnings = Volatile.Read(ref _warnings), unseen = Volatile.Read(ref _unseen), infos = Volatile.Read(ref _infos);
			if (errors == _shownErrors && warnings == _shownWarnings && unseen == _shownUnseen && infos == _shownInfos)
			{
				return false;
			}
			(_shownErrors, _shownWarnings, _shownUnseen, _shownInfos) = (errors, warnings, unseen, infos);
			_errorText.Text = errors.ToString(CultureInfo.InvariantCulture);
			_warnText.Text = warnings.ToString(CultureInfo.InvariantCulture);
			Brush quiet = Brush("TextSecondaryBrush");
			_errorIcon.Foreground = _errorText.Foreground = errors > 0 ? Brush("DangerBrush") : quiet;
			_warnIcon.Foreground = _warnText.Foreground = warnings > 0 ? Warning : quiet;
			// An unseen error turns the button red until the log opens.
			Button.Background = unseen > 0 ? Brush("DangerSoftBrush") : new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));
			_showErrors.Content = Label("\uEA39", L.F("Errors {0}", errors));
			_showWarnings.Content = Label("\uE7BA", L.F("Warnings {0}", warnings));
			_showInfos.Content = Label("\uE946", L.F("Info {0}", infos));
			return true;
		}

		// ---- Open and close --------------------------------------------------------------------------

		private void Opening()
		{
			if (Button.XamlRoot is { } root)
			{
				_body.Width = Math.Max(480, Math.Min(1200, root.Size.Width - 40));
				_body.Height = Math.Clamp(root.Size.Height * 0.5, 260, 560);
			}
			Interlocked.Exchange(ref _unseen, 0);
			_pending.Clear();
			_open = true;
			// The backlog: the last StudioLog lines and this run's Studio exceptions, in time order.
			_lines.Clear();
			_lines.AddRange(StudioLog.Snapshot().Select(e => new LogLine(e.At, e.Level, e.Part, e.Message, null)));
			lock (_studioGate)
			{
				_lines.AddRange(_studioLines);
			}
			_lines.Sort((a, b) => a.At.CompareTo(b.At));
			Trim();
			Rebuild();
			Badge();
		}

		private void Closing()
		{
			_open = false;
			_pending.Clear();
			_rows.Clear();
			_grouped.Clear();
			_lines.Clear();
		}

		// The docked Library's Output log tab shows the body in its zone instead of the flyout.
		internal bool Docked { get; private set; }

		internal void DockIn(Border host)
		{
			if (Docked)
			{
				return;
			}
			_flyout.Hide();
			_flyout.Content = null;
			host.Child = _body;
			Docked = true;
			Opening();
			_body.Width = double.NaN;
			_body.Height = double.NaN;
		}

		internal void Undock(Border host)
		{
			if (!Docked)
			{
				return;
			}
			Closing();
			host.Child = null;
			_flyout.Content = _body;
			Docked = false;
		}

		// New lines since the last tick, added to the rows shown; the list follows the end unless a row is
		// selected.
		private void Drain()
		{
			bool added = false;
			while (_pending.TryDequeue(out LogLine line))
			{
				_lines.Add(line);
				added |= Show(line);
			}
			Trim();
			if (added)
			{
				Badge();
				if (_list.SelectedItems.Count == 0 && _rows.Count > 0)
				{
					_list.ScrollIntoView(_rows[^1]);
				}
			}
		}

		private void Trim()
		{
			if (_lines.Count > Keep)
			{
				_lines.RemoveRange(0, _lines.Count - Keep);
			}
		}

		// ---- Filters and rows ------------------------------------------------------------------------

		private bool _refilling;

		// A filter clicked in the console: saved, so the next launch and the Preferences window show it.
		private void Filtered()
		{
			Change("console filters", () => (_s.ConsoleErrors, _s.ConsoleWarnings, _s.ConsoleInfos, _s.ConsoleCollapse) =
				(_showErrors.IsChecked == true, _showWarnings.IsChecked == true, _showInfos.IsChecked == true, _group.IsChecked == true));
			Rebuild();
		}

		// The filters set in the Preferences window, shown at once.
		public void ApplyFilters()
		{
			(_showErrors.IsChecked, _showWarnings.IsChecked, _showInfos.IsChecked, _group.IsChecked) = (_s.ConsoleErrors, _s.ConsoleWarnings, _s.ConsoleInfos, _s.ConsoleCollapse);
			Rebuild();
		}

		private void Rebuild()
		{
			if (!_open || _refilling)
			{
				return;
			}
			// The part list: every part seen, sorted, the choice kept.
			string? part = _parts.SelectedIndex > 0 ? _parts.SelectedItem as string : null;
			string[] parts = _lines.Select(l => l.Part).Distinct().OrderBy(p => p, StringComparer.Ordinal).ToArray();
			if (!parts.SequenceEqual(_parts.Items.Skip(1).Cast<string>()))
			{
				// Refilling the list fires SelectionChanged: those calls wait for this one.
				_refilling = true;
				try
				{
					_parts.Items.Clear();
					_parts.Items.Add(L.T("All parts"));
					parts.ToList().ForEach(_parts.Items.Add);
					_parts.SelectedIndex = part != null && parts.Contains(part) ? Array.IndexOf(parts, part) + 1 : 0;
				}
				finally
				{
					_refilling = false;
				}
			}
			_rows.Clear();
			_grouped.Clear();
			_lines.ForEach(l => Show(l));
			if (_rows.Count > 0)
			{
				_list.ScrollIntoView(_rows[^1]);
			}
		}

		private bool Visible(LogLine line)
		{
			if (line.At < _clearedAt)
			{
				return false;
			}
			bool level = line.Level switch { "ERR" => _showErrors.IsChecked == true, "WRN" => _showWarnings.IsChecked == true, _ => _showInfos.IsChecked == true };
			string? part = _parts.SelectedIndex > 0 ? _parts.SelectedItem as string : null;
			string search = _search.Text.Trim();
			return level && (part == null || line.Part == part)
				&& (search.Length == 0 || line.Message.Contains(search, StringComparison.OrdinalIgnoreCase) || line.Part.Contains(search, StringComparison.OrdinalIgnoreCase));
		}

		// One line into the rows shown: a new row, or its group's row again at the end with one more.
		private bool Show(LogLine line)
		{
			if (!Visible(line))
			{
				return false;
			}
			string key = line.Level + "|" + line.Part + "|" + line.Message;
			if (_group.IsChecked == true && _grouped.TryGetValue(key, out LogRow? row))
			{
				row.Count++;
				row.At = line.At;
				row.Detail = line.Detail ?? row.Detail;
				if (_list.ContainerFromItem(row) is ListViewItem { ContentTemplateRoot: Grid grid })
				{
					var cells = grid.Children.OfType<TextBlock>().ToArray();
					cells[0].Text = row.At.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
					cells[4].Text = $"\u00D7{row.Count}";
				}
				return true;
			}
			row = new LogRow { At = line.At, Level = line.Level, Part = line.Part, Message = line.Message, Detail = line.Detail };
			_rows.Add(row);
			if (_group.IsChecked == true)
			{
				_grouped[key] = row;
			}
			return true;
		}

		private const string RowTemplate =
			"<DataTemplate xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\">" +
			"<Grid ColumnSpacing=\"12\" MinHeight=\"22\">" +
			"<Grid.RowDefinitions><RowDefinition Height=\"Auto\"/><RowDefinition Height=\"Auto\"/></Grid.RowDefinitions>" +
			"<Grid.ColumnDefinitions><ColumnDefinition Width=\"92\"/><ColumnDefinition Width=\"30\"/><ColumnDefinition Width=\"110\"/><ColumnDefinition Width=\"*\"/><ColumnDefinition Width=\"Auto\"/></Grid.ColumnDefinitions>" +
			"<TextBlock FontSize=\"12\" VerticalAlignment=\"Center\"/>" +
			"<TextBlock Grid.Column=\"1\" FontSize=\"12\" VerticalAlignment=\"Center\"/>" +
			"<TextBlock Grid.Column=\"2\" FontSize=\"12\" VerticalAlignment=\"Center\" TextTrimming=\"CharacterEllipsis\"/>" +
			"<TextBlock Grid.Column=\"3\" FontSize=\"12\" VerticalAlignment=\"Center\" TextTrimming=\"CharacterEllipsis\"/>" +
			"<TextBlock Grid.Column=\"4\" FontSize=\"12\" VerticalAlignment=\"Center\"/>" +
			"</Grid></DataTemplate>";

		private void Fill(ContainerContentChangingEventArgs e)
		{
			if (e.InRecycleQueue || e.ItemContainer.ContentTemplateRoot is not Grid grid || e.Item is not LogRow row)
			{
				return;
			}
			var cells = grid.Children.OfType<TextBlock>().ToArray();
			FontFamily mono = Font("MonoFont");
			Array.ForEach(cells, c => c.FontFamily = mono);
			cells[0].Text = row.At.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
			cells[0].Foreground = Brush("TextSecondaryBrush");
			cells[1].Text = row.Level;
			cells[1].Foreground = row.Level switch { "ERR" => Brush("DangerBrush"), "WRN" => Warning, _ => Brush("TextSecondaryBrush") };
			cells[2].Text = row.Part;
			cells[2].Foreground = Brush("TextSecondaryBrush");
			cells[3].Text = row.Message;
			// Narrow (a side dock, a small window): the message, what a row is for, takes a line of its own under
			// the time, level and part, wrapped on up to three lines, instead of a few letters in its column.
			bool narrow = _narrow;
			Grid.SetRow(cells[3], narrow ? 1 : 0);
			Grid.SetColumn(cells[3], narrow ? 0 : 3);
			Grid.SetColumnSpan(cells[3], narrow ? 5 : 1);
			cells[3].TextWrapping = narrow ? TextWrapping.Wrap : TextWrapping.NoWrap;
			cells[3].MaxLines = narrow ? 3 : 0;
			cells[3].Margin = narrow ? new Thickness(0, 0, 0, 6) : new Thickness(0);
			cells[4].Text = row.Count > 1 ? $"×{row.Count}" : "";
			cells[4].Foreground = Brush("TextSecondaryBrush");
			ToolTipService.SetToolTip(grid, row.Detail is { Length: > 0 } d ? row.Message + "\n" + d : row.Message);
		}

		// ---- Copy and clear --------------------------------------------------------------------------

		private void Copy()
		{
			IEnumerable<LogRow> rows = _list.SelectedItems.Count > 0 ? _list.SelectedItems.Cast<LogRow>() : _rows;
			var text = new StringBuilder();
			foreach (LogRow row in rows)
			{
				text.Append(row.At.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture)).Append(' ').Append(row.Level).Append(" [").Append(row.Part).Append("] ").Append(row.Message);
				text.AppendLine(row.Count > 1 ? $" (x{row.Count})" : "");
				if (row.Detail is { Length: > 0 } detail)
				{
					text.AppendLine(detail);
				}
			}
			var package = new DataPackage();
			package.SetText(text.ToString());
			Clipboard.SetContent(package);
		}

		private void Clear()
		{
			_clearedAt = DateTime.Now;
			Interlocked.Exchange(ref _errors, 0);
			Interlocked.Exchange(ref _warnings, 0);
			Interlocked.Exchange(ref _infos, 0);
			Interlocked.Exchange(ref _unseen, 0);
			Rebuild();
			Badge();
		}

		// ---- Small pieces ----------------------------------------------------------------------------

		private static readonly Brush Warning = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 230, 170, 60));

		private static StackPanel Label(string glyph, string text) => new()
		{
			Orientation = Orientation.Horizontal,
			Spacing = 6,
			Children = { new FontIcon { Glyph = glyph, FontSize = 12 }, new TextBlock { Text = text, FontSize = 12 } },
		};

		private static ToggleButton Filter(string glyph, string text, bool on) => new()
		{
			Content = Label(glyph, text),
			IsChecked = on,
			Padding = new Thickness(10, 4, 10, 5),
		};

		private static Microsoft.UI.Xaml.Controls.Button Tool(string glyph, string text, string tip)
		{
			var button = new Microsoft.UI.Xaml.Controls.Button { Content = Label(glyph, text), Padding = new Thickness(10, 4, 10, 5) };
			ToolTipService.SetToolTip(button, tip);
			return button;
		}
	}
}
