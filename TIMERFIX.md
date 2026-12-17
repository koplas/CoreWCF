# CoreWCF timer fix for .NET

This fork builds Primitives, Http, WebHttp, NetFramingBase and NetTcp from **v1.9.2** with a shared
one-shot runtime timer in each timer manager. It keeps the original package IDs
for compatibility. The packages are unofficial and have a distinct version.

## Install

Use the GitHub Packages feed `https://nuget.pkg.github.com/koplas/index.json`.
On Windows, with a GitHub personal access token (classic) with `read:packages`
in `GH_PACKAGES_TOKEN`, register the source once:

```powershell
dotnet nuget add source https://nuget.pkg.github.com/koplas/index.json `
  --name koplas --username YOUR_GITHUB_LOGIN --password $env:GH_PACKAGES_TOKEN
```

Pin the packages needed by the consuming project. For a BasicHttp service:

```xml
<PackageReference Include="CoreWCF.Primitives" Version="[1.9.2.1-timerfix.3]" />
<PackageReference Include="CoreWCF.Http" Version="[1.9.2.1-timerfix.3]" />
```

Run `dotnet restore`. If a repository clears inherited sources, add the named
source to its NuGet configuration as well. Keep credentials outside source control.

For offline restore, unpack the `corewcf-packages` artifact from the publishing
workflow into a directory and use that directory as a local NuGet feed.

## Build locally from a full clone

```powershell
dotnet test src/CoreWCF.Primitives/tests/CoreWCF.Primitives.Tests.csproj -c Release -f net10.0 -p:TestTargetFrameworks=net10.0
foreach ($name in 'Primitives', 'Http', 'WebHttp', 'NetFramingBase', 'NetTcp') {
  dotnet pack "src/CoreWCF.$name/src/CoreWCF.$name.csproj" -c Release `
    "-p:CustomAfterMicrosoftCommonTargets=$PWD/eng/KoplasPackages.targets" `
    -p:KoplasVersion=1.9.2.1-timerfix.3 -o bin/packages
}
```

The `koplas-v1.9.2.1-timerfix.3` tag triggers the GitHub Packages workflow.
Use a new suffix for subsequent builds. The first commit on the patch branch
contains the runtime fix and regression tests separately from fork packaging.
