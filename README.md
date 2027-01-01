<p align="center"><img src="src/S2ModKit.Desktop/Assets/S2ModKit.ico" width="128" alt="S2ModKit icon"></p>

# Source 2 Mod Kit for Deadlock

**[Download for Windows](https://github.com/Ainzak/Source-2-Mod-Kit-for-DeadLock/releases/latest)** · **[S2ModKit on GameBanana](https://gamebanana.com/tools/24877)** · [Desktop guide](docs/USER-GUIDE.md#7-desktop-app-mod-manager-preview-parts-and-colours)

S2ModKit is a desktop app for finding, managing and editing Deadlock mods. Try a skin on a moving
hero, change individual parts and save your own version without leaving the app.

## Get started

1. Choose the **Windows installer** for GameBanana 1-click installs, or extract the **portable ZIP** to a writable folder.
2. Open **S2ModKit.exe**. If it can't find Deadlock through Steam, go to **Settings → Game → Change** and select the `game` folder containing `citadel`.
3. Open **Browse GameBanana** to find a mod, or install a local VPK, ZIP, 7z or RAR file. Open **My mods** to preview it and choose what to enable.

The 3D preview requires OpenGL 4.6. S2ModKit is a community project independent of Valve. Game assets are not included.

## Manage your mods

- Group mods by hero, filter by name or type, switch versions and check for new files on GameBanana.
- See which files conflict and which mod wins. Change the load order and save different setups as **Profiles**.
- Merge mods into one package. Use **Split** to switch back to the originals.
- Choose a built-in theme or customize the colours yourself.

## Preview and edit

- **Compare models and sounds.** Switch between the original hero and different skins. Play ability animations, pause and scrub the timeline. Listen to a sound replacement alongside the original.
- **Edit multiple parts at once.** Click the model to pick a part or hover over the list to highlight it. Use **Select multiple parts** or **Select all** to recolour, resize or move parts together. Enter exact values or use the sliders.
- **Customize the look.** Hide or rotate parts, pick a colour directly from the model, or limit a recolour to similar shades. Adjust shine, glow and transparency. Save glow settings as presets.
- **Add effects.** Browse effects from the game or another mod, preview them and place them on a hero.
- **Build edited mod** saves a separate copy and remembers your edits. No Valve tools are needed for these edits.

Glow and transparency can look different under in-game lighting. Check the result in Deadlock.

## Pictures (WIP)

Use different images for hero portraits, icons, backgrounds and the Normal, Critical and Gloat cards in one mod.
Drag images onto individual slots, adjust cropping and brightness, and compare each result with the original.

You can also replace the Patron portrait above the fireplace and other paintings in the Hideout.
**Animated GIFs play on the Patron portrait.** Other slots use the first frame.

## After a Deadlock update

- Run **Check mods** to find outdated files and see which mods the app can repair. **Re-apply edits** rebuilds saved changes against updated files.
- If a patch disabled mod loading, close Deadlock and use **Settings → Mods → Enable mod loading**. S2ModKit backs up `gameinfo.gi` before adding missing entries.

## Optional command line

Use `s2mod.exe` for [automation](docs/AUTOMATION.md), advanced geometry shaping and Blender position imports.
See the [CLI reference](docs/CLI-REFERENCE.md) and [model editing limits](docs/COMPATIBILITY.md).

## Building from source

Requires the .NET SDK version pinned by `global.json`.

```powershell
dotnet restore S2ModKit.slnx
dotnet build S2ModKit.slnx --configuration Release
dotnet test --solution S2ModKit.slnx --configuration Release --no-build
```

For contributor checks, use `scripts/Invoke-Verification.ps1`.

## License

S2ModKit is released under the MIT License. Dependency notices are in
[THIRD-PARTY-NOTICES](THIRD-PARTY-NOTICES), with the shipped runtime inventory in
[THIRD-PARTY-SBOM.json](THIRD-PARTY-SBOM.json).

Security reports and contribution guidance are in [SECURITY.md](SECURITY.md) and
[CONTRIBUTING.md](CONTRIBUTING.md).
