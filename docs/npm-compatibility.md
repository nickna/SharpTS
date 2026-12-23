# npm package compatibility

SharpTS runs the packages locked in [RealNpmPackages](../tests/fixtures/RealNpmPackages)
through the interpreter and compiler. The UUID tests also cover ESM named imports.

| Package | Tested version | Exercised surface |
| --- | --- | --- |
| `ms` | 2.1.3 | Parse and format durations |
| `uuid` | 11.1.1 | CommonJS `v4` and ESM `v4`, `validate`, and `NIL` |
| `debug` | 4.3.4 | Load the factory and create a namespaced logger |
| `semver` | 7.8.6 | `valid`, `gt`, and `satisfies` |
| `minimatch` | 11.0.15 | Basic positive and negative glob matching |
| `yaml` | 2.8.3 | Parse a mapping and load the stringify function |
| `lodash` | 4.18.1 | Load the callable export, `chunk`, and `flatten` |

This matrix covers only the listed APIs. The `minimatch` pin and its scoped
`@isaacs/nonrecursive-glob-match` 1.1.8 override keep the unminified CommonJS
entry points. Revisit both pins when SharpTS can parse the minified entry points.

## Run the matrix

Use the Node.js version in `.node-version` and run both checks from the repository root.

```bash
npm audit --prefix tests/fixtures/RealNpmPackages
dotnet test tests/SharpTS.Tests/SharpTS.Tests.csproj --filter "Category=npm"
```

The fixture runs `npm ci --ignore-scripts` in a fresh temporary directory. It uses
npm's download cache and needs registry access for uncached packages. Confirm the
tests ran, as the fixture skips them if npm is unavailable or setup fails.

When extending the matrix, update the fixture manifest and lockfile, exercise
observable behavior in both modes, and update this table in the same change.
