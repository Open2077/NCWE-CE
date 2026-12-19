// SPDX-License-Identifier: GPL-3.0-only
#nullable enable
using System.IO;
using NCWE.Formats;
using WolvenKit.RED4.Archive.CR2W;
using WolvenKit.RED4.Archive.IO;
using WolvenKit.RED4.Types;
using NCWE.Core;

namespace NCWE.Formats.Fx;

public static class FxArchiveReader
{
	public static CR2WFile? ReadFileToleratingDefaultValues(GameArchiveIndex index, string depotPath)
	{
		byte[]? bytes = index.ReadBytes(depotPath);
		if (bytes is null)
		{
			return null;
		}

		using var input = new MemoryStream(bytes);
		using var reader = new CR2WReader(input);
		reader.ParsingError += TolerateInvalidDefaultValue;
		try
		{
			return reader.ReadFile(out CR2WFile? file) == EFileReadErrorCodes.NoError ? file : null;
		}
		catch (WolvenKit.RED4.Types.Exceptions.InvalidParsingException ex)
		{
			// These two resource readers negative-cache null results. Keep other malformed FX files
			// from escaping into a compiler-generated exception filter in GameArchiveIndex.
			StudioLog.Warn("fx-reader", $"{depotPath}: not readable, left out of the preview ({ex.Message})");
			return null;
		}
	}

	private static bool TolerateInvalidDefaultValue(ParsingErrorEventArgs error)
	{
		// CR2WReader has already deserialized the property's value; this event only reports that the
		// file serialized it even though it equals the type's default.
		return error is InvalidDefaultValueEventArgs;
	}
}
