# Navigation export regression checks

Run `dotnet run --project tests/NavigationExport -c Release` from the repository root with the SDK in `global.json`. The checks use synthetic navigation tiles and an in-memory sector in place of the game's. No game installation is needed. A failed check exits with an error.

The values expected of a navigation sector of the project's own are those of the 3,811 navigation sectors and 17,244 navigation nodes of the base game (2.51), which all share them. Only the height of the box in the streaming block differs on purpose: it goes the streaming range past the lowest and the highest tile.
