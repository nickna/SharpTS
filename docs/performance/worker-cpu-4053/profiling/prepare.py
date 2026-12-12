"""Copy the stock pool and kernel, and add clocks around the worker call and pool await."""

import shutil
import sys
from pathlib import Path


def replace_once(source, old, new):
    if source.count(old) != 1:
        raise ValueError(f"Expected one occurrence of {old!r} in the stock driver")
    return source.replace(old, new)


root, target = (Path(p).resolve() for p in sys.argv[1:])
stock = root / "benchmarks/cross-runtime/scripts"
(target / "workers").mkdir(exist_ok=True, parents=True)
shutil.copy2(stock / "workers/cpu-kernel.ts", target / "workers/cpu-kernel.ts")
clock = """
function stamp(): number {
    const t: number[] = process.hrtime();
    return t[0] * 1000 + t[1] / 1000000;
}
"""
worker = (stock / "workers/cpu-worker.ts").read_text()
worker = replace_once(worker, "if (parentPort === null)", clock + "\nif (parentPort === null)")
worker = replace_once(worker, "const checksum: number =",
                      "const started: number = stamp();\n        const checksum: number =")
worker = replace_once(worker, 'parentPort!.postMessage({ kind: "result", checksum });',
                      'const finished: number = stamp();\n'
                      '        parentPort!.postMessage({ kind: "result", checksum, started, finished });')
(target / "workers/cpu-worker.ts").write_text(worker)

pool, _ = (stock / "worker-scaling.ts").read_text().split("function runWorkerCase(", 1)
main = replace_once(pool, 'import { bench, benchAsync } from "./lib/bench.ts";', '')
main = replace_once(main, "function createWorkerPool(",
                    clock + "\nconst starts: number[] = [];\nconst ends: number[] = [];\nfunction createWorkerPool(")
main = replace_once(main, 'resolveResult(message.checksum);',
                    'starts[i] = message.started;\n                    ends[i] = message.finished;\n'
                    '                    resolveResult(message.checksum);')
main += """
function pause(): Promise<void> { return new Promise((resolve: any) => setTimeout(resolve, 120)); }
async function main(): Promise<void> {
    const workers: number = Number(process.env.PROFILE_WORKERS || "8");
    const trials: number = Number(process.env.PROFILE_TRIALS || "120");
    const warm: number = Number(process.env.PROFILE_WARM || "120");
    const total: number = 200000;
    const expected: number = 114663196;
    const meta: any = import.meta;
    const pool: any = createWorkerPool(workers, meta.dirname + "/workers/cpu-worker.ts");
    const rows: string[] = [];
    try {
        await pool.ready;
        for (let j: number = -warm; j < trials; j++) {
            if (j === 0) { console.log("PROFILE_BEGIN"); await pause(); }
            const begin: number = stamp();
            const got: number = await pool.run(total);
            const end: number = stamp();
            if (got !== expected) throw new Error("checksum: " + got);
            if (j >= 0 || j < -warm + 2) {
                rows.push(j + "|" + begin + "|" + end + "|" + starts.join(",") + "|" + ends.join(","));
            }
        }
        console.log("PROFILE_END");
        await pause();
        for (let k: number = 0; k < rows.length; k++) console.log("TRIAL|" + rows[k]);
    } finally { await pool.close(); }
}
main().catch((error: any) => { console.error(error); process.exitCode = 1; });
"""
(target / "main.ts").write_text(main)
