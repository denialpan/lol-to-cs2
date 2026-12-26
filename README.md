# lol to cs2

a simple tool to preview League of Legends assets from a game install and then do stuff with it

## Run

Requirements:

- Windows 10 or newer
- .NET 10 SDK
- A League of Legends installation

```powershell
dotnet restore
dotnet run --project .\LeagueVfxViewer\LeagueVfxViewer.csproj
```

### Features
- model skinning and animation preview
- VFX asset rendering and exporting to a recognizable Source 2 `.vpcf` format

**Note: VFX previews and exports to `.vpcf` is incomplete and does not have true visual parity due to some VFX properties not having direct translations to Source 2**