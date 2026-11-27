# Third-party notices

This mod is a fork of **[roosterdevv/granny-coop](https://github.com/roosterdevv/granny-coop)**
(MIT). The original copyright notice is kept in [LICENSE](LICENSE).

The installer `GrannyCoop-Setup.exe` carries two unmodified third-party files:

| Component | Version | License | Source |
|---|---|---|---|
| MelonLoader (`MelonLoader.x64.zip`) | 0.7.3 | Apache License 2.0 | https://github.com/LavaGang/MelonLoader |
| .NET 6 Runtime installer (`dotnet-runtime-6.0.36-win-x64.exe`) | 6.0.36 | MIT (.NET runtime); Microsoft redistribution terms | https://dotnet.microsoft.com |

Both are downloaded at build time from the URLs pinned in `tools/build-setup.ps1` and
checked against a fixed size and SHA-256 before they are embedded.

**Granny** is a game by DVloper. This project contains no game files, code or assets
from Granny; you need your own copy of the game on Steam. This is an unofficial fan mod,
not affiliated with or endorsed by DVloper or Valve.
