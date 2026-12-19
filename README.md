# ValoTools

**English** · [Türkçe](README.tr.md)

ValoTools is a VALORANT-themed desktop app built with C# and .NET 10 WPF. It loads playable agents from the [Valorant API](https://valorant-api.com/v1/agents?isPlayableCharacter=true). When Riot Client and VALORANT are running, it detects the region from local session data and attempts to lock your chosen agent during agent select.

You can filter agents by role or search by name. The connection card in the lower-left corner displays your Riot name and tag when it detects a VALORANT session. The editable logo source is at `assets/ValoTools.svg`, and the app icon is at `assets/ValoTools.ico`.

The **Ajan Skinleri** (Agent Loadouts) page lets you assign custom weapon skin, color variant, and gun-buddy presets to each agent (either by picking from your owned cosmetics in a four-column arsenal editor or by snapshotting your active in-game loadout). When auto-apply is enabled, locking an agent during agent select automatically equips that agent's saved skin preset before the match starts.

The **Oyuncu Skinleri** page lists players in the current match by BLUE and RED team and displays the selected player's equipped weapon skins and gun buddies in a four-column VALORANT arsenal layout. It checks the current match ID every 10 seconds and loads player names, agents, weapon skins, and buddies when you open the page or when the match changes.

The **Mesaj Geçmişi** page lists active Riot conversations and participant names from the local client. It requests a conversation's message history only after you select it; message text stays on your computer and is not saved by ValoTools.

The optional **Discord RPC** toggle publishes your current VALORANT state to Discord Rich Presence, including queue, map, agent, and live score when available. It connects to the running Discord desktop client over local IPC through the open-source [Discord RPC C#](https://github.com/Lachee/discord-rpc-csharp) library and can be disabled from the sidebar.

This integration currently reuses the Discord application ID from ValoCord, so Discord displays the name registered to that application. A ValoTools-branded presence needs a ValoTools application ID in the Discord Developer Portal. Discord also limits RPC access for unapproved applications to approved testers.

The interface supports **Turkish (`TR`), English (`EN`), German (`DE`), and Russian (`RU`)**, selectable live from the sidebar. It uses Figtree for body text and Barlow Condensed for headings (with system font fallbacks for Cyrillic glyphs). Both fonts are bundled with the app; their license texts are in `assets/fonts`.

## Run from source

Windows and the .NET 10 SDK are required.

```powershell
git clone https://github.com/Aronshire/ValoTools.git
cd ValoTools
dotnet run --project ValoTools.csproj
```

Select an agent and click **START MONITORING** (**İZLEMEYİ BAŞLAT**). You can switch the UI language between `TR`, `EN`, `DE`, and `RU` at any time from the sidebar. There is no manual region selector. The app checks the VALORANT session's GLZ address first, Riot Client region data next, and the current ShooterGame log last. If it cannot determine the region reliably, it displays an error instead of silently choosing a default.

Running `./installer/build.ps1` creates a small framework-dependent app in `dist\ValoTools-1.2.9` and the installer beside it. The portable app requires the .NET 10 Desktop Runtime; the installer includes that runtime. On first launch, ValoTools reads existing settings from an older ValoInsta installation.

## Windows installer

`dist\ValoTools-Setup-1.2.9.exe` installs ValoTools on x64 Windows 10/11. It includes the .NET 10 Desktop Runtime, installs for the current user without administrator privileges, adds a Start menu shortcut, offers an optional desktop shortcut, and can be removed through Windows Apps settings. It also upgrades an older ValoInsta installation using the same app ID.

The installed app checks [GitHub Releases](https://github.com/Aronshire/ValoTools/releases/latest) for updates at startup and every 30 minutes while running. The sidebar shows the current version and a **GÜNCELLEMEYİ KONTROL ET** (Check for updates) button. When a new version is available, the app downloads `ValoTools-Setup-<version>.exe` in the background, verifies it against the SHA-256 digest published by GitHub, and shows a **GÜNCELLEMEYİ KUR** (Install update) button. Installation starts when you click that button. Builds run from source do not check automatically, but you can use the manual button.

To rebuild the installer, install the .NET 10 SDK and Inno Setup 7, then run:

```powershell
./installer/build.ps1
```

The installer script is at `installer/ValoTools.iss`. The current distribution does not use a code-signing certificate, so Windows cannot verify its publisher.

See the [code-signing policy](CODE_SIGNING_POLICY.md) for the current signing status and planned process, and the [privacy policy](PRIVACY.md) for the local data and network connections the app uses.

## Publish a new version

Keep `Version` in `ValoTools.csproj` and `AppVersion` in `installer/ValoTools.iss` in sync. Push your changes to GitHub, then push a `vX.Y.Z` tag pointing to the same commit. `.github/workflows/release.yml` builds the Windows installer and publishes it as a GitHub Release asset. Installed clients download the new version the next time they check for updates. You can also build the installer locally with `./installer/build.ps1`.

## Verification

```powershell
dotnet build ValoTools.csproj
dotnet run --project tests\RegionResolverCheck\RegionResolverCheck.csproj
dotnet run --project tests\UpdateCheck\UpdateCheck.csproj
```

This app uses unofficial game-client endpoints. The actual agent-lock flow must be tested with an active VALORANT session and match. The lockfile, token, and pregame methods in [Valorant.js](https://github.com/aronshire/Valorant.js) served as references; ValoTools does not depend on that project's fixed client version.

## License

ValoTools source code is released under the [MIT License](LICENSE). The bundled Figtree and Barlow Condensed fonts have their own SIL Open Font License 1.1 terms, available in `assets/fonts`.
