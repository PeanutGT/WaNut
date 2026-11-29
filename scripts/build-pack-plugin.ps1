# Builds WaNut's Paper resource pack plugin (src/WaNut.PackPlugin) with Maven and copies the jar to
# src/WaNut.Core/Packs/Live/WaNutPacks.jar, which WaNut.Core embeds. Needs a JDK 17+ and Maven on PATH.
# Run from anywhere after changing the plugin: pwsh scripts/build-pack-plugin.ps1
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'src/WaNut.PackPlugin'
& mvn -q -B -f (Join-Path $project 'pom.xml') package
if ($LASTEXITCODE -ne 0) { throw 'Building the pack plugin failed.' }
$jar = Join-Path $project 'target/WaNutPacks.jar'
Copy-Item $jar (Join-Path $root 'src/WaNut.Core/Packs/Live/WaNutPacks.jar') -Force
"{0}  {1:N1} KB" -f $jar, ((Get-Item $jar).Length / 1KB)
