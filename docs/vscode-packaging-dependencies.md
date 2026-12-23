# VS Code packaging dependency review

On 2026-12-22, `npm audit` reported 8 high and 8 moderate findings in the
previous lockfile. The production-only audit reported one moderate finding.
With Node 22.23.2 and the updated lockfile, both audits reported zero findings.

## Extension runtime

The only affected production package was `semver`. The lockfile selects
[the patched 7.8.6 release](https://github.com/advisories/GHSA-rfgr-cjwv-66j6)
within the range allowed by `vscode-languageclient` 9.0.1. The extension keeps
its VS Code 1.85 minimum. The language client still uses `minimatch` 5.1.9
with the existing `brace-expansion` 2.1.7 override.

## Packaging tools

- VSCE 4.1.1 drops the old `cheerio` and `glob` dependency trees and uses
  `parse5` 8.1.1 in this lockfile.
- Removing the Azure Identity override lets `@azure/identity` 4.14.1 select
  `@azure/msal-node` 7.2.5. This version includes the
  [MSAL fix](https://github.com/advisories/GHSA-xcx6-jx8p-x3h5) and removes the
  [affected UUID dependency](https://github.com/advisories/GHSA-w5hq-g745-h8pq).
- VSCE 4.1.1 requests `minimatch` `^10.2.6`. Its scoped override selects 11.0.22
  to address the [glob pattern](https://github.com/advisories/GHSA-g3hv-75wg-m249)
  and [escaping](https://github.com/advisories/GHSA-c859-jr93-m5j4) advisories.
  Remove the override when VSCE accepts a patched version. Check the VSIX file
  list after each upgrade because VSCE uses `minimatch` to apply `.vscodeignore`.

## Verification

Run from the repository root with the Node version in `.node-version`.

```powershell
npm ci --ignore-scripts --prefix extensions/vscode-sharpts
npm audit --prefix extensions/vscode-sharpts
npm audit --omit=dev --prefix extensions/vscode-sharpts
npm test --prefix extensions/vscode-sharpts
npm run package --prefix extensions/vscode-sharpts
```

Compare the VSIX under `extensions/vscode-sharpts` with the one produced by
[shipping preparation](../scripts/editor-smoke/vscode-shipping/README.md).
Both archives contained all eight production packages at their locked versions,
the language server and the debug adapter. Neither included packaging tools,
Azure authentication libraries, TypeScript sources or source maps.
