# ValoTools project rules

## Product and naming

- The application and GitHub project are named **ValoTools**. `ValoInsta` is the local folder and legacy settings name; keep it only where compatibility requires it.
- The project is a C# / .NET 10 WPF desktop application with a VALORANT visual theme.
- Use [`https://github.com/aronshire/Valorant.js`](https://github.com/aronshire/Valorant.js) as a reference when Riot client or VALORANT endpoint behavior needs comparison. It is a reference, not a runtime dependency.

## Privacy and Riot integration

- Read VALORANT state through HTTP requests to the local Riot Client and Riot game endpoints. **Do not read process memory, scan memory, inject into the game, hook it, or create an in-game overlay.**
- Automatically determine the region from the active local session, Riot Client region data, or recent `ShooterGame.log` data. Do not add a manual region selector or silently guess a default region.
- Obtain playable agents from `https://valorant-api.com/v1/agents?isPlayableCharacter=true`; keep role filtering and owned-agent handling. Brimstone, Sage, Sova, Phoenix, and Jett are default-unlocked agents.
- Keep Riot credentials and tokens in memory; never print credentials or tokens. For request debugging, log paths, status codes, and only the minimum sanitized/truncated response detail needed. Never log chat message contents or conversation query values.
- Discord Rich Presence is optional and controlled by its sidebar toggle. Use the existing `DiscordRichPresence` / Lachee library integration. Riot presence fields such as `sessionLoopState` may be nested under `matchPresenceData` or `partyPresenceData`; support both nested and older flat payloads.
- Keep the debug console opt-in and off during normal use. When enabled for diagnosis, log request paths and status codes with credentials redacted; hide message bodies and sensitive query values.

## Interface and features

- Keep all feature pages within the existing sidebar navigation and match the app's dark, VALORANT-inspired design. Use smooth transitions, clear hover states, and the custom scrollbar style; avoid default-looking buttons or controls.
- Use Figtree for body text and Barlow Condensed for headings. Keep the ValoTools logo and icon in the app UI.
- The agent page should support search, role/category filtering, and refreshing the agent catalog. The sidebar connection card should clearly show when VALORANT is detected and display the Riot ID when available.
- The **Oyuncu Skinleri** page is opened from the `KONTROL` sidebar. Check the current-game match ID every 10 seconds; reload the roster and loadouts only when the ID changes. If there is no active core-game match, say that the user should wait for their match to start. Separate players into BLUE and RED, show player names as `GameName#TagLine`, and display agent, weapon-skin, and buddy artwork when available.
- The **Mesaj Geçmişi** page is opened from the same sidebar. Load active conversations from local `GET /chat/v6/conversations`, resolve participant names using local `GET /chat/v5/participants`, and request `GET /chat/v6/messages?cid=...` only after the user selects a conversation. Message contents stay in memory; do not save, log, or send them to Discord or an external service.
- Discord status should be refreshed from local Riot state while enabled and stopped when disabled or when the app closes.
- Show the current app version and a manual **Güncellemeyi kontrol et** action. Installed builds should check GitHub Releases for a newer setup, download and verify its published SHA-256, then install only after the user chooses the install action.

## Documentation, versioning, and release

- Keep `README.md` in English and `README.tr.md` in Turkish. Keep privacy documentation accurate when adding features or network requests.
- In README references to the Valorant.js project, use its GitHub URL; do not use the local `C:\Projects\Valorant.js` path.
- Do not commit or publish a release unless the user explicitly asks.
- For a requested release, keep `Version` in `ValoTools.csproj` and `AppVersion` in `installer/ValoTools.iss` identical. Update versioned installer paths in both READMEs.
- Build release artifacts with `installer/build.ps1`; the GitHub Actions workflow triggered by a `vX.Y.Z` tag runs release checks, builds the Windows setup, and publishes it. Verify the workflow and Release asset after pushing.
- Keep the portable app framework-dependent and the setup installer self-contained as configured. Do not switch to a 140 MB single-file portable executable; the setup may include the .NET runtime.
