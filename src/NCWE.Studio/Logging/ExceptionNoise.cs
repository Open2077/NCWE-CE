// SPDX-License-Identifier: GPL-3.0-only
// Handled refusals that Studio's exception trace lists as errors.
// App.TraceException writes every first-chance exception to exceptions.log, handled or not, and the
// in-app console counts those lines. The exceptions below are caught by the caller on purpose:
//  - a game mesh with no render buffer (852 of the 105,498 meshes are collision-only), an entity
//    with no mesh to merge, a display-only mesh opened for editing;
//  - population settings that the game's own data states against NCWE's validation (duplicate
//    community entry or time period names, a workspot NodeRef outside the $/ form): PopulationOf
//    catches the InvalidDataException and leaves that node without population settings. Each
//    distinct name made a new line, hundreds per session;
//  - the volume guard's refusal (VolumeGuard.GuardRefusal): a confirmation asked, logged by the guard at INF;
//  - a network or TLS stream read that ends because its connection was closed (ObjectDisposedException on a
//    NetworkStream or SslStream, thrown in NetworkStream.ReadAsync under SslStream's frame read).
// App.TraceException asks ExceptionNoise.Expected first: true leaves the exception
// out of exceptions.log, and each kind goes once to studio.log at debug level, so the line is
// kept where an error count does not see it.
using System;
using System.Collections.Concurrent;
using System.IO;
using NCWE.Core;
using NCWE.Render;

namespace NCWE.Studio;

public static class ExceptionNoise
{
	private static readonly ConcurrentDictionary<string, byte> Logged = new ConcurrentDictionary<string, byte>();

	// The message up to its first colon: the part that names the kind, not the entry.
	private static string Kind(string message)
	{
		int colon = message.IndexOf(':');
		return colon > 0 ? message.Substring(0, colon) : message;
	}

	// An exception thrown while logging reaches this handler again: the second call answers false.
	[ThreadStatic]
	private static bool _inside;

	// Never throws: it runs inside the first-chance handler.
	public static bool Expected(Exception e)
	{
		if (_inside)
		{
			return false;
		}
		_inside = true;
		try
		{
			string message = e.Message ?? "";
			bool expected = e switch
			{
				// The volume guard's refusal (VolumeGuard.cs): a confirmation asked, logged there at INF.
				VolumeGuard.GuardRefusal => true,
				// A socket closed under a pending read (an HTTP keep-alive, cloud or collaboration connection
				// disposed by its owner): the read's own caller catches it, and no data was waiting on that stream.
				// Before InvalidOperationException, which it derives from.
				ObjectDisposedException disposed => disposed.ObjectName is "System.Net.Sockets.NetworkStream" or "System.Net.Security.SslStream",
				NotSupportedException => message.StartsWith("Resource has no supported static mesh render buffer", StringComparison.Ordinal),
				InvalidOperationException => message.StartsWith("Bended mesh from the archives; display only", StringComparison.Ordinal),
				InvalidDataException => message.StartsWith("Nothing to merge: the entity has no displayable mesh", StringComparison.Ordinal)
					|| message.StartsWith("Duplicate community entry name", StringComparison.Ordinal)
					|| message.StartsWith("Duplicate community time period", StringComparison.Ordinal)
					|| message.StartsWith("Population names must have", StringComparison.Ordinal)
					|| message.StartsWith("An NPC needs a Character record", StringComparison.Ordinal)
					|| message.StartsWith("A NodeRef starts with", StringComparison.Ordinal),
				_ => false
			};
			if (expected && Logged.TryAdd(e.GetType().Name + ": " + Kind(message), 0))
			{
				StudioLog.Debug("studio-errors", $"expected refusal left out of exceptions.log: {e.GetType().Name}: {message}");
			}
			return expected;
		}
		catch (Exception)
		{
			return false;
		}
		finally
		{
			_inside = false;
		}
	}
}
