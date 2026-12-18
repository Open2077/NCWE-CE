// SPDX-License-Identifier: GPL-3.0-only
// The shared change events of Studio's extensions (push, not polling).
// The thing that changes tells its listeners; a listener never re-reads a value on a timer.
// - DocumentChanged(remote): an EditorDocument step. NCWE.Core raises it on Execute, AmendAdded, Undo and Redo
//   with remote = false, on ApplyExternal (an op from another collaborator in Live) with remote = true. NCWE.Core does
//   not reference NCWE.Render: it calls the delegates of NCWE.Core.DocumentChangeEvents, which Install sets (from
//   FogFeed.Update's first call). A listener that writes into the document reacts to local steps only,
//   so a peer's edit is never echoed back as a local one.
// - SelectionChanged: StudioSession.SelectionChanged, from LinkedGroups.Expand at its head (linked groups on or off).
// - MeshAssetsChanged: StudioSession stored or dropped mesh assets (StudioSession.SetWorldAssets and SetWorldAssetsDelta call MeshAssetsStored):
//   a streamed mesh, or the result of a project mesh edit, is ready.
// - NodesRead: LightNodeFeed read a sector's light nodes in full, raised on the FogFeed read thread.
// - D3DRenderer.MaterialDataArrived: a texture or a surface read landed, from any thread (below).
// The first three are coalesced: a mark sets a bit, the first mark of a batch posts one flush to the UI thread,
// and the flush raises each marked event once, after the call that changed things has returned. Marks allocate
// nothing; a flush costs one post.
// Two synchronous events, for listeners that must see a step before any coalesced flush (TextureScale):
// LocalEditing at the head of EditorDocument.Execute (the project as it is before the step), and RemoteApplied
// at the return of ApplyExternal, with the peer's op itself.
using System;
using System.Threading;
using Microsoft.UI.Xaml;
using NCWE.Core;
using NCWE.Render;
using NCWE.Studio.Session;

namespace NCWE.Studio;

internal static class StudioEvents
{
	private const string Part = "events";

	public static event Action<bool>? DocumentChanged;

	public static event Action? SelectionChanged;

	public static event Action? MeshAssetsChanged;

	public static event Action? NodesRead;

	internal static event Action<EditorDocument, ProjectDelta>? RemoteApplied;

	internal static event Action<EditorDocument>? LocalEditing;

	static StudioEvents()
	{
		try
		{
			TextureScale.Listen();
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "texture scale not listening to document changes", ex);
		}
	}

	private static bool _installed;

	// Studio's session, as FogFeed.Update last saw it (UI thread), for listeners that act on it (TextureScale).
	internal static StudioSession? Session { get; private set; }

	// From FogFeed.Update (every frame, from the first one): keeps the session, and hands the document hooks to
	// NCWE.Core once. True when they are set.
	public static bool Install(StudioSession session)
	{
		Session = session;
		if (_installed)
		{
			return true;
		}
		_installed = true;
		try
		{
			DocumentChangeEvents.Editing = BeforeLocalEdit;
			DocumentChangeEvents.Edited = LocalEdit;
			DocumentChangeEvents.External = ExternalApplied;
			StudioLog.Info(Part, "document change events installed");
			return true;
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "document change events not installed: texture scale off", ex);
			return false;
		}
	}

	// From NCWE.Core at the head of EditorDocument.Execute.
	public static void BeforeLocalEdit(EditorDocument document)
	{
		try
		{
			LocalEditing?.Invoke(document);
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "a listener before a local step failed", ex);
		}
	}

	private const int LocalBit = 1, RemoteBit = 2, SelectionBit = 4, MeshesBit = 8;

	private static int _pending;

	private static int _scheduled;

	private static DispatcherTimer? _post;

	private static SynchronizationContext? _context;

	private static int _uiThread;

	private static readonly SendOrPostCallback FlushCallback = _ => Flush();

	// For view_settings and the measurements: flushes run and marks received since start.
	public static long Flushes { get; private set; }

	public static long Marks;

	// From NCWE.Core at each return of EditorDocument.Execute, AmendAdded, Undo and Redo.
	public static void LocalEdit(EditorDocument document) => Mark(LocalBit);

	// From NCWE.Core at each return of EditorDocument.ApplyExternal(delta).
	public static void ExternalApplied(EditorDocument document, ProjectDelta delta)
	{
		try
		{
			RemoteApplied?.Invoke(document, delta);
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "a listener of a remote op failed", ex);
		}
		Mark(RemoteBit);
	}

	// From LinkedGroups.Expand, at the head of StudioSession.SelectionChanged.
	public static void SelectionMoved() => Mark(SelectionBit);

	// From StudioSession.SetWorldAssets and SetWorldAssetsDelta.
	public static void MeshAssetsStored() => Mark(MeshesBit);

	// A listener that queued work waiting for a mesh asks for one MeshAssetsChanged pass after the current call,
	// for a mesh that may already be loaded.
	internal static void RecheckMeshes() => Mark(MeshesBit);

	// From LightNodeFeed after a full sector read, on the FogFeed read thread: not coalesced, not posted.
	internal static void RaiseNodesRead()
	{
		try
		{
			NodesRead?.Invoke();
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "a NodesRead listener failed", ex);
		}
	}

	private static void Mark(int bit)
	{
		Interlocked.Increment(ref Marks);
		Interlocked.Or(ref _pending, bit);
		if (Interlocked.Exchange(ref _scheduled, 1) == 0 && !Schedule())
		{
			// No UI thread known yet: the next mark made on the UI thread posts the flush.
			Volatile.Write(ref _scheduled, 0);
		}
	}

	private static bool Schedule()
	{
		try
		{
			int thread = Environment.CurrentManagedThreadId;
			if (_post == null && SynchronizationContext.Current is { } context)
			{
				_context = context;
				_uiThread = thread;
				_post = new DispatcherTimer { Interval = TimeSpan.Zero };
				_post.Tick += OnPost;
			}
			if (_post != null && thread == _uiThread)
			{
				_post.Start();
				return true;
			}
			if (_context != null)
			{
				_context.Post(FlushCallback, null);
				return true;
			}
		}
		catch (Exception ex)
		{
			StudioLog.Error(Part, "change events not posted to the UI thread", ex);
		}
		return false;
	}

	private static void OnPost(object? sender, object e)
	{
		_post?.Stop();
		Flush();
	}

	private static void Flush()
	{
		Volatile.Write(ref _scheduled, 0);
		int bits = Interlocked.Exchange(ref _pending, 0);
		if (bits == 0)
		{
			return;
		}
		Flushes++;
		if ((bits & LocalBit) != 0)
		{
			Raise(DocumentChanged, false, "DocumentChanged(local)");
		}
		if ((bits & RemoteBit) != 0)
		{
			Raise(DocumentChanged, true, "DocumentChanged(remote)");
		}
		if ((bits & SelectionBit) != 0)
		{
			Raise(SelectionChanged, "SelectionChanged");
		}
		if ((bits & MeshesBit) != 0)
		{
			Raise(MeshAssetsChanged, "MeshAssetsChanged");
		}
	}

	// Each listener on its own: one that throws is logged and the others still run.
	private static void Raise(Action<bool>? handlers, bool remote, string name)
	{
		if (handlers == null)
		{
			return;
		}
		foreach (Delegate handler in handlers.GetInvocationList())
		{
			try
			{
				((Action<bool>)handler)(remote);
			}
			catch (Exception ex)
			{
				StudioLog.Error(Part, $"a {name} listener failed ({handler.Method.DeclaringType?.Name}.{handler.Method.Name})", ex);
			}
		}
	}

	private static void Raise(Action? handlers, string name)
	{
		if (handlers == null)
		{
			return;
		}
		foreach (Delegate handler in handlers.GetInvocationList())
		{
			try
			{
				((Action)handler)();
			}
			catch (Exception ex)
			{
				StudioLog.Error(Part, $"a {name} listener failed ({handler.Method.DeclaringType?.Name}.{handler.Method.Name})", ex);
			}
		}
	}

	// Test entry point (tools/polling-check): runs a pending flush at once, without a UI thread.
	public static void FlushNow() => Flush();
}
