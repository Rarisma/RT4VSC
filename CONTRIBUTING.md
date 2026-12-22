# Contributing

## Build

You need Node 24.5 or later and the .NET 8 SDK or later (for the XAML language server).

```sh
npm ci
npm run package                              # builds rt4vsc-<version>.vsix
code --install-extension rt4vsc-<version>.vsix
```

To work on it, run `npm run build` and `npm run build:server`, then start VS Code with `code --extensionDevelopmentPath="$PWD"`.

## Layout

| Folder | |
|---|---|
| `src/<tweak>/` | Extension-host code. Each tweak exports `activate()`, and `src/extension.ts` starts them all. |
| `webview/` | Code that runs inside the markdown, PDF and Pi webviews |
| `media/`, `resources/` | Styles, icons, walkthrough pages; XAML grammar and templates |
| `xaml-server/` | The XAML language server (.NET) |
| `test/` | Integration tests, grammar snapshots and their fixtures |

The markdown tweak's folders are called `obsidian`, its name before it was released.

## Test

```sh
npm run typecheck
npm test                    # unit tests: every *.test.ts in src/ and webview/
npm run test:grammar        # XAML grammar snapshots
npm run test:server         # XAML language server (xUnit)
npm run test:integration    # all suites in a real VS Code; or: node scripts/integration.mjs pdf
ZOTERO_API_KEY=… npm run test:live   # writes a throwaway item to your real library, then deletes it
```

`VSCODE_TEST_VERSION=1.106.0 npm run test:integration` runs against the oldest VS Code we support. Run it when you use a newer API or browser feature.

## Adding a tweak

1. Create `src/<tweak>/index.ts` exporting `activate(context)`, and add it to the list in `src/extension.ts`.
2. Prefix its commands, settings, views and context keys with `rt4vsc.<tweak>.`.
3. Give it an `rt4vsc.<tweak>.enabled` setting: add it to `src/features.ts` and `package.json`, set `feature` in `src/extension.ts`, and start the `when` of its views, commands, menu items and keys with `config.rt4vsc.<tweak>.enabled`.
4. If a setting affects which program runs or how, give it the `machine` or `machine-overridable` scope and list it in `restrictedConfigurations`. `src/test/manifest.test.ts` checks this and the step before.
5. Open web links with `openLink` from `src/browser`, which refuses schemes that can start programs.

## Private add-on

The markdown editor has a hook for features that can't be published, such as ones tied to a personal account (`src/obsidian/addon.ts`). If a git-ignored `private/` folder exists, builds include it and `npm run package` names the file `rt4vsc-<version>-private.vsix`. The public repository and releases don't have one, and nothing depends on it. `npm run package:public` leaves it out.

## Releasing

1. Set the version in `package.json`, run `npm install --package-lock-only`, and add it to `CHANGELOG.md`.
2. Push a tag `v<version>`. The Release workflow (`build.yml`) tests and builds from a clean checkout, attaches the `.vsix` to a GitHub release, and publishes it to the VS Code Marketplace.

The Marketplace accepts it through a [Trusted Publishing](https://code.visualstudio.com/api/working-with-extensions/publishing-extension) policy for the repository `RT4VSC`, the workflow `build.yml` and the environment `stable`; changing any of those names means changing the policy too. To publish to Open VSX as well, add an `OVSX_PAT` secret to the `stable` environment and set the repository variable `PUBLISH_OPENVSX` to `true`.
