"""Replay the v3 drivers once per runtime and compare their results outside timing.

Run from the repository root after a Release build. Pass a new output directory.
The JSON keys match snapshot case IDs so omissions can be checked independently.
"""

import argparse
import json
import math
import os
from pathlib import Path
import shutil
import subprocess


def instrument(scripts):
    # Keep the original timing code reachable during compilation. Only the
    # temporary copy takes the extra branch. Both entry points already honor
    # the same case filters before the guard declaration.
    harness = scripts / "lib/bench.ts"
    marker = "    let guard: number = 0;"
    before, between, after = harness.read_text(encoding="utf-8").split(marker)

    def check(prefix):
        return f'''    if (process.env.SHARPTS_AUDIT === "1") {{
        const actual: number = {prefix}fn();
        validateExpected(name, param, actual, expected);
        console.log("CHECK:" + name + ":" + param + ":" + actual + ":" + (expected !== undefined));
        return;
    }}
{marker}'''

    harness.write_text(before + check("") + between + check("await ") + after, encoding="utf-8")
    driver = scripts / "math-min-max.ts"
    marker = "const a: number = 7 + seed;"
    source = driver.read_text(encoding="utf-8")
    if source.count(marker) != 1:
        raise ValueError("Cannot locate the math input seed")
    driver.write_text(source.replace(marker, 'console.log("SEED:" + seed); ' + marker), encoding="utf-8")


def comparable(name, n, value, seed):
    if name.startswith("math-"):
        if seed not in (0, 1):
            raise ValueError("Missing or invalid Date.now parity")
        a = 7 + seed
        expected = {
            "math-min-zero": math.inf,
            "math-max-one": a * n,
            "math-min-two": sum(min(i % 97, i % 89) for i in range(n)),
            "math-max-several": a * n + n // 2,
            "math-max-several-invariant": a * n,
            "math-min-dynamic": 7 * ((n + 1) // 2) + (4 + seed) * (n // 2),
            "math-max-spread": a * n,
        }[name]
        if value != expected:
            raise ValueError(f"{name} returned {value}, expected {expected} for seed {seed}")
        return "seed checked"
    if not math.isfinite(value):
        raise ValueError(f"Unexpected nonfinite result for {name}")
    if name in ("error-first-stack-read-every-1024", "error-repeated-stack-read-every-1024"):
        if value <= 0 or not value.is_integer():
            raise ValueError("Expected a positive stack length")
        return "stack length checked"
    if name == "worker-lifecycle":
        # The driver also validates each exit code before adding it.
        if value not in (n, 2 * n):
            raise ValueError(f"Unexpected lifecycle checksum {value}")
        return "exit checked"
    return value


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    output = args.output.resolve()
    output.mkdir(parents=True)
    scripts = output / "scripts"
    shutil.copytree("benchmarks/cross-runtime/scripts", scripts)
    instrument(scripts)
    cli = Path("src/SharpTS/bin/Release/net10.0/SharpTS.dll").resolve()
    env = {k: v for k, v in os.environ.items() if not k.startswith("SHARPTS_BENCH_")}
    env["SHARPTS_AUDIT"] = "1"
    results = {}
    for source in sorted(scripts.glob("*.ts")):
        assembly = output / (source.stem + ".dll")
        subprocess.run(["dotnet", cli, "--no-tsconfig", "--compile", source, "-o", assembly],
                       env=env, check=True)
        commands = {
            "compiled": ["dotnet", assembly],
            "interpreter": ["dotnet", cli, "--no-tsconfig", source],
            "node": ["node", "--experimental-strip-types", "--no-warnings", source],
            "bun": ["bun", "run", source],
        }
        comparisons = {}
        for mode, command in commands.items():
            print(source.stem, mode, flush=True)
            log = output / f"{source.stem}.{mode}.txt"
            with log.open("wb") as stream:
                subprocess.run(command, env=env, stdout=stream, check=True)
            seed = None
            count = 0
            for line in log.read_text(encoding="utf-8-sig").splitlines():
                if line.startswith("SEED:"):
                    seed = int(line[5:])
                if not line.startswith("CHECK:"):
                    continue
                _, name, n, raw, expected = line.split(":")
                key = f"{source.stem}/{name}?n={n}"
                row = results.setdefault(key, {})
                if mode in row:
                    raise ValueError(f"Duplicate {key} in {mode}")
                row[mode] = dict(value=raw, seed=seed, expected=expected == "true")
                check = comparable(name, int(n), float(raw), seed), expected
                if comparisons.setdefault(key, check) != check:
                    raise ValueError(f"Checksum disagreement for {key} in {mode}: {row}")
                count += 1
            if not count:
                raise ValueError(f"No checksums in {log}")
        for key in comparisons:
            if results[key].keys() != commands.keys():
                raise ValueError(f"Missing runtime for {key}")
    if len(results) != 336:
        raise ValueError(f"Expected 336 cases, found {len(results)}")
    (output / "checksums.json").write_text(json.dumps(results, indent=2), encoding="utf-8")
    print(f"Checked {len(results)} cases across four runtimes")


if __name__ == "__main__":
    main()
