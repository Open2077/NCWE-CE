// SPDX-License-Identifier: GPL-3.0-only
// The archive half of GiCells: a GI cell's resource read with WolvenKit.
using NCWE.Core;
using WolvenKit.RED4.Archive.CR2W;
using WolvenKit.RED4.Types;

namespace NCWE.Formats;

public static class GiCellReader
{
	// The cell's resource read from the archives, its buffer taken as bytes (WolvenKit's own GI buffer parse is left out:
	// it makes one object per surfel). Null when the archives hold no such cell.
	// index is the GameArchiveIndex the hook hands over as object.
	public static byte[]? ReadBuffer(object index, string path)
	{
		if (((GameArchiveIndex)index).ReadBytes(path) is not byte[] bytes)
		{
			return null;
		}
		using var input = new System.IO.MemoryStream(bytes);
		using var reader = new WolvenKit.RED4.Archive.IO.CR2WReader(input);
		reader.ParsingError += SectorReading.Tolerate;
		if (reader.ReadFile(out CR2WFile? file, false) != WolvenKit.RED4.Archive.IO.EFileReadErrorCodes.NoError || file?.RootChunk is not CGIDataResource resource
			|| resource.Data?.Buffer is not { } buffer)
		{
			throw new InvalidOperationException("not readable as a CGIDataResource with a data buffer");
		}
		return buffer.GetBytes();
	}
}
