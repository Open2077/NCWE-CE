// SPDX-License-Identifier: GPL-3.0-only
// The game's materials in Add ▸ Materials.
// Studio already wears a game material as is, without a copy into the bank: its slot picker has a
// Game filter (MainWindow.GameChoices searches the index's .mi, .mt and .remt files, and
// ApplyGameMaterial puts the path on the slot). The Add ▸ Materials panel, where materials are
// dragged onto meshes, showed only the project's materials and the bank.
// Append is called at the end of MainWindow.RefreshMaterialPane, on every path. With two
// cards for the first matches. A card dragged onto a mesh or a slot goes through Studio's drop
// (MaterialChoice.GamePath). Its menu puts it on the selection or keeps a copy in the bank.
// Budget: the search runs on a pool thread 250 ms after the last keystroke (one search per pause,
// a later one drops the earlier), a linear pass over the index's names as Studio's picker does.
// At most 24 cards, added 4 per UI turn; their previews go through Studio's own preview queue.
// Switch: none (the section appears only for a search).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NCWE.Core;
using NCWE.Render;
using NCWE.Studio.Session;

namespace NCWE.Studio;

internal static class GameMaterials
{
	private const string Part = "game-materials";

	private const int Shown = 24;

	private const int MinLetters = 2;

	private const int PauseMs = 250;

	private const int PerTurn = 4;
	private static string Hint => L.T("Worn as is: drag one onto a mesh or a slot. Nothing is copied into your bank.");

	private static int _generation;

	// Called on the UI thread after each refresh of the Add ▸ Materials panel.
	public static void Append(MainWindow window, StudioSession session)
	{
		try
		{
			if (window._materialList is not StackPanel list
				|| window.AddSearch is not TextBox search)
			{
				StudioLog.Warn(Part, "MainWindow material pane members not found: no game section");
				return;
			}
			string query = search.Text.Trim();
			int generation = Interlocked.Increment(ref _generation);
			if (query.Length < MinLetters)
			{
				list.Children.Add(MainWindow.SectionTitle(L.T("The game"), L.T("Type two letters or more to search the game's materials. ") + Hint));
				return;
			}
			UIElement title = MainWindow.SectionTitle(L.T("The game · searching…"), Hint);
			list.Children.Add(title);
			object? owner = window._materialCardsOwner;
			// WinUI puts its dispatcher behind the UI thread's SynchronizationContext.
			SynchronizationContext ui = SynchronizationContext.Current ?? throw new InvalidOperationException("no UI synchronization context");
			Task.Run(async () =>
			{
				await Task.Delay(PauseMs);
				if (generation != Volatile.Read(ref _generation))
				{
					return;
				}
				var watch = Stopwatch.StartNew();
				IList choices;
				try
				{
					choices = MainWindow.GameChoices(session, query);
				}
				catch (Exception ex)
				{
					StudioLog.Error(Part, $"game material search failed for \"{query}\"", ex);
					return;
				}
				long searchMs = watch.ElapsedMilliseconds;
				ui.Post(_ => Fill(window, session, list, title, owner, generation, query, choices, searchMs), null);
			});
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "game section not added", ex);
		}
	}

	private static void Fill(MainWindow window, StudioSession session, StackPanel list, UIElement title, object? owner, int generation, string query, IList choices, long searchMs)
	{
		try
		{
			// The panel was rebuilt or the search changed since: that refresh has its own section.
			if (generation != Volatile.Read(ref _generation) || !ReferenceEquals(owner, window._materialCardsOwner))
			{
				return;
			}
			int at = list.Children.IndexOf(title);
			if (at < 0)
			{
				return;
			}
			string heading = choices.Count == 0 ? L.T("The game · nothing found")
				: choices.Count > Shown ? L.F("The game · first {0} of {1}, type more to narrow", Shown, choices.Count) : L.F("The game · {0}", choices.Count);
			list.Children[at] = MainWindow.SectionTitle(heading, Hint);
			if (choices.Count == 0)
			{
				return;
			}
			var grid = (Panel)MainWindow.CardGrid();
			list.Children.Insert(at + 1, grid);
			MainWindow.MaterialChoice[] shown = choices.Cast<MainWindow.MaterialChoice>().Take(Shown).ToArray();
			SynchronizationContext ui = SynchronizationContext.Current!;
			long slowest = 0;
			// A Studio card costs about 7 ms on the UI thread (measured: 24 in 162 ms): a few per
			// dispatcher turn, so typing and the view stay fluid.
			void AddFrom(int first)
			{
				try
				{
					if (generation != Volatile.Read(ref _generation) || !ReferenceEquals(owner, window._materialCardsOwner))
					{
						return;
					}
					var batch = Stopwatch.StartNew();
					foreach (MainWindow.MaterialChoice choice in shown.Skip(first).Take(PerTurn))
					{
						string path = choice.GamePath!;
						Action<MenuFlyout> fill = menu => Menu(window, session, menu, path);
						grid.Children.Add(window.MaterialCard(session, owner!, choice, fill));
					}
					slowest = Math.Max(slowest, batch.ElapsedMilliseconds);
					if (first + PerTurn < shown.Length)
					{
						ui.Post(_ => AddFrom(first + PerTurn), null);
						return;
					}
					StudioLog.Debug(Part, $"\"{query}\": {choices.Count} found in {searchMs} ms, {shown.Length} cards, the slowest turn {slowest} ms");
				}
				catch (Exception ex)
				{
					StudioLog.Error(Part, "game material cards not shown", ex);
				}
			}
			AddFrom(0);
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "game material cards not shown", ex);
		}
	}

	// A game card's menu: put it on the selection (a slot or every slot), or keep a copy in the bank.
	private static void Menu(MainWindow window, StudioSession session, MenuFlyout menu, string path)
	{
		try
		{
			Action<string?> put = slot =>
			{
				try
				{
					string[] ids = session.SelectedIds.ToArray();
					session.ApplyGameMaterial(ids, slot, path);
				}
				catch (Exception ex)
				{
					StudioLog.Error(Part, $"{path} not put on the selection", ex);
				}
			};
			window.AddSlotChoices(session, menu, L.T("Put on the selection"), put);
			var keep = new MenuFlyoutItem { Text = L.T("Keep a copy in the bank") };
			keep.Click += (_, _) =>
			{
				try
				{
					session.ImportMaterialFileToBank(path, true, "");
				}
				catch (Exception ex)
				{
					StudioLog.Error(Part, $"{path} not kept in the bank", ex);
				}
			};
			menu.Items.Add(keep);
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "game card menu not built", ex);
		}
	}
}
