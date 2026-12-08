# Third-party notices

WaNut uses the components below under their own licenses. These licenses allow use inside proprietary software as long as the notices are kept. The WaNut license in `LICENSE` does not apply to them.

| Component | License | Source |
|---|---|---|
| CommunityToolkit.Mvvm | MIT | https://github.com/CommunityToolkit/dotnet |
| Microsoft.Extensions.DependencyInjection, System.Security.Cryptography.ProtectedData | MIT | https://github.com/dotnet/runtime |
| SSH.NET | MIT | https://github.com/sshnet/SSH.NET |
| BouncyCastle.Cryptography | MIT | https://github.com/bcgit/bc-csharp |
| Mono.Nat | MIT | https://github.com/mono/Mono.Nat |
| Velopack | MIT | https://github.com/velopack/velopack |
| Chiron GoRound TC (bundled font) | SIL OFL 1.1 | `../src/WaNut.App/Assets/Fonts/ChironGoRoundTC-LICENSE.txt` |

Notes:
- The WaNut Paper plugin (`../src/WaNut.PackPlugin`) compiles against `paper-api` as a provided dependency and does not bundle it.
- Minecraft server jars, Java (Temurin), Paper, Fabric, Forge, NeoForge, spark and mods are downloaded at run time from their own sites and are not part of WaNut. They keep their own licenses.
- Test-only packages (xunit, coverlet, Microsoft.NET.Test.Sdk) are not shipped.

Each MIT notice requires this text to be kept: "Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated documentation files, to deal in the software without restriction, subject to the copyright notice and this permission notice being included in all copies or substantial portions of the software. THE SOFTWARE IS PROVIDED \"AS IS\", WITHOUT WARRANTY OF ANY KIND." The full copyright lines are in each project's repository above.
