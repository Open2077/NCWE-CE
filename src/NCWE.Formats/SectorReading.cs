// SPDX-License-Identifier: GPL-3.0-only
// One parsing-error policy for Studio's own sector reads (fog
// volumes, light nodes, light channel volumes).
// Studio 1.0.0 ships a WolvenKit.RED4 older than game 2.5. Some 2.5 sectors store a field with
// another type than that library expects: WorldWidgetComponent.widgetResource is written as rRef
// where the library expects raRef. RedPackageReader raises InvalidRTTIEventArgs for it and, when
// nobody handles it, throws: the whole sector was lost, 67 sectors with their fog
// volumes and light channels (log lines "... not read: InvalidRTTIException").
// Handled here: an unknown default value (as Studio's own CrowdProfiles.ReadSector does), and a
// type mismatch, whose value is dropped: the property keeps its default. None of Studio's
// readers uses such a field. Each mismatched property is logged once.
// An enum value that the library's enum lacks (ERadioStationList.NONE in 143 sectors, EDoorType
// carrying a property name in 2) made Red4Reader.ReadCEnum throw: RedPackageReader swallowed it and
// dropped the property, but every throw was a first-chance exception in Studio's exceptions.log.
// A handle stored as another class than the library expects (handle:DemolitionContainer where
// handle:EngDemoContainer is expected, in 3 device controller states) made Studio's own reader lose
// the whole sector. TolerateSector answers both events: the enum as its zero value, the mismatched
// value dropped so the property keeps its default. Studio's own sector reader gets it through the
// head of SectorReader.TolerateSectorParsingError.
using System.Collections.Concurrent;
using WolvenKit.RED4.Types;
using NCWE.Core;

namespace NCWE.Formats;

public static class SectorReading
{
	private static readonly ConcurrentDictionary<string, byte> Logged = new ConcurrentDictionary<string, byte>();

	// Handles an unknown enum value and a type mismatch; false for every other kind of event.
	public static bool TolerateSector(ParsingErrorEventArgs error)
	{
		switch (error)
		{
			case InvalidEnumValueEventArgs unknown:
				unknown.Value = (System.Enum)System.Enum.ToObject(unknown.EnumType, 0);
				if (Logged.TryAdd(unknown.EnumType.Name + "." + unknown.StringValue, 0))
				{
					StudioLog.Debug("sectors", $"{unknown.EnumType.Name}: value {unknown.StringValue} is not in the library's enum; read as its zero value");
				}
				return true;
			case InvalidRTTIEventArgs rtti:
				rtti.Value = null;
				if (Logged.TryAdd(rtti.PropertyName, 0))
				{
					StudioLog.Debug("sectors", $"{rtti.PropertyName}: stored as {rtti.ActualType}, read as {rtti.ExpectedType} expected; value left at its default");
				}
				return true;
			default:
				return false;
		}
	}

	public static bool Tolerate(ParsingErrorEventArgs error)
	{
		return error is InvalidDefaultValueEventArgs || TolerateSector(error);
	}
}
