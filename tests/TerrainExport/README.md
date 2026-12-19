# Terrain export regression checks

Run `dotnet run --project tests/TerrainExport -c Release` from the repository root with the SDK in `global.json`. The checks use synthetic streaming descriptors and an in-memory sector. No game installation is needed. A failed check exits with an error.

Each edited cell includes a 64 m margin for plant offsets. Overlapping search areas share one read per sector. An old access point skill check can be ignored during this read because it contains no plant data. The export reports the field and sector in progress and terrain notes. Other unhandled parsing errors stop the export.
