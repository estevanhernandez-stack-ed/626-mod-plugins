# 626-mod-plugins

Signed, off-Store plugins for the [626 Mod Launcher](https://github.com/estevanhernandez-stack-ed/626-mod-launcher) — the mod-source integrations that live off the Microsoft Store and are delivered separately so the core launcher doesn't carry vendor API dependencies.

## What's here

| Plugin | Description |
|---|---|
| `ModManager.Plugin.Nexus` | Nexus Mods integration — identify, metadata, update-check, endorse/abstain, bulk endorsement sync, name search (GraphQL v2, for loose-mod identify). References only `ModManager.Plugins.Abstractions` + the BCL. |

## How a release works

Tag `nexus-v<semver>` (e.g. `nexus-v0.8.0`) and push. CI:

1. Runs the plugin test suite against `ModManager.Plugins.Abstractions 0.8.0` from NuGet.
2. Builds the plugin dll in Release.
3. Signs the dll with the private key from `PLUGIN_SIGNING_KEY` (repo secret, PKCS#8 PEM or base64-encoded PEM).
4. Writes `plugins.json` — the index the launcher fetches — and signs that too.
5. Creates a published GitHub Release tagged `nexus-v<ver>` with the dll, its `.sig`, `plugins.json`, and `plugins.json.sig`.

The launcher verifies every plugin against a pinned ECDSA P-256 public key before loading. A bad or missing signature is a hard reject — nothing loads.

## Local development

```
dotnet test tests/ModManager.Plugin.Nexus.Tests/ModManager.Plugin.Nexus.Tests.csproj
dotnet build src/ModManager.Plugin.Nexus/ModManager.Plugin.Nexus.csproj -c Release
dotnet build tools/PluginSign
```

No key required to build or test. The signer (`tools/PluginSign`) only runs in CI and reads `PLUGIN_SIGNING_KEY` from the environment.
