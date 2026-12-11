"""Prepare phase timing, empty-job and GC variants of the stock allocation driver."""
import argparse
from pathlib import Path
import shutil


def replace_once(source, before, after):
    if source.count(before) != 1:
        raise ValueError(f"Expected one occurrence of {before!r} in benchmark source")
    return source.replace(before, after)


def prepare(destination):
    stock = Path(__file__).resolve().parents[3] / "benchmarks/cross-runtime/scripts"
    destination.mkdir(parents=True)
    for source, name in [
        ("lib/worker-pool.ts", "pool.ts"),
        ("workers/allocation-kernel.ts", "kernel.ts"),
        ("workers/allocation-expected.ts", "expected.ts"),
    ]:
        shutil.copyfile(stock / source, destination / name)
    worker = (stock / "workers/allocation-worker.ts").read_text()
    for name, kernel_file in [("worker", "kernel"), ("phase-worker", "phase-kernel")]:
        (destination / f"{name}.ts").write_text(
            replace_once(worker, "./allocation-kernel.ts", f"./{kernel_file}.ts")
        )
    kernel = (destination / "kernel.ts").read_text()
    instrumented = PHASE_CLOCK + kernel
    for statement, variable in [
        ("    const records:", "before"),
        ("    let checksum:", "afterBuild"),
        ("    return checksum;", "afterWalk"),
    ]:
        instrumented = replace_once(
            instrumented, statement, f"    const {variable}: number = clock.length;\n{statement}"
        )
    (destination / "phase-kernel.ts").write_text(instrumented)
    (destination / "phase.ts").write_text(PHASE_HOST)
    (destination / "boundary.ts").write_text(BOUNDARY_GC)

    zero = destination / "zero"
    for name in ["lib/bench.ts", "lib/worker-pool.ts", "workers/allocation-worker.ts", "workers/allocation-kernel.ts"]:
        target = zero / name
        target.parent.mkdir(exist_ok=True, parents=True)
        shutil.copyfile(stock / name, target)
    driver = (stock / "worker-allocation-scaling.ts").read_text()
    driver = replace_once(driver, "totalItems: number = 20000;", "totalItems: number = 0;")
    driver = replace_once(driver, "expected: number = 800178000;", "expected: number = 0;")
    (zero / "worker-allocation-scaling.ts").write_text(driver)


PHASE_CLOCK = """let trials: number = 0;
let buildTotal: number = 0;
let walkTotal: number = 0;
function report(build: number, walk: number): void {
    trials = trials + 1;
    if (trials > 150) {
        buildTotal = buildTotal + build;
        walkTotal = walkTotal + walk;
    }
    if (trials === 300) console.log("PHASE:" + (buildTotal / 150) + ":" + (walkTotal / 150));
}
let clockStage: number = 0;
let clockBefore: number = 0;
let clockMiddle: number = 0;
class PhaseClock {
    get length(): number {
        const stamp: number[] = process.hrtime();
        const time: number = stamp[0] * 1000 + stamp[1] / 1000000;
        if (clockStage === 0) clockBefore = time;
        if (clockStage === 1) clockMiddle = time;
        if (clockStage === 2) report(clockMiddle - clockBefore, time - clockMiddle);
        clockStage = (clockStage + 1) % 3;
        return time;
    }
}
const clock: PhaseClock = new PhaseClock();
"""

PHASE_HOST = """import { createWorkerPool } from "./pool.ts";
import { allocationChecksum } from "./phase-kernel.ts";
async function main(): Promise<void> {
    const workers: number = Number(process.env.PROFILE_WORKERS || "0");
    const meta: any = import.meta;
    const pool: any = workers === 0 ? null : createWorkerPool(1,meta.dirname + "/phase-worker.ts");
    if (pool !== null) await pool.ready;
    try {
        for (let i: number = 0; i < 300; i++) {
            const value: number = pool === null ? allocationChecksum(0, 20000) : await pool.run(20000);
            if (value !== 800178000) throw new Error("checksum: " + value);
        }
    } finally { if (pool !== null) await pool.close(); }
}
main().catch((error: any) => { console.error(error); process.exitCode = 1; });
"""

BOUNDARY_GC = """import { createWorkerPool } from "./pool.ts";
import { allocationChecksum } from "./kernel.ts";
import { expectedAllocationChecksum } from "./expected.ts";
import { performance } from "perf_hooks";
function serial(partitions: number): number {
    let sum: number = 0;
    for (let p: number = 0; p < partitions; p++) sum = sum + allocationChecksum(p * 20000, (p + 1) * 20000);
    return sum;
}
async function main(): Promise<void> {
    const signed: number = Number(process.env.PROFILE_WORKERS);
    const partitions: number = Math.abs(signed);
    const meta: any = import.meta;
    const pool: any = signed < 0 ? null : createWorkerPool(partitions,meta.dirname + "/worker.ts");
    const expected: number = expectedAllocationChecksum(0,partitions * 20000);
    if (pool !== null) await pool.ready;
    try {
        const start: number = performance.now();
        let value: number = 0;
        do {
            value = pool === null ? serial(partitions) : await pool.run(partitions * 20000);
            if (value !== expected) throw new Error("warmup: " + value);
        } while (performance.now() - start < 1000);
        console.log("GC_BEGIN");
        for (let i: number = 0; i < 20; i++) {
            value = pool === null ? serial(partitions) : await pool.run(partitions * 20000);
            if (value !== expected) throw new Error("phase: " + value);
        }
        console.log("GC_END");
    } finally { if (pool !== null) await pool.close(); }
}
main().catch((error: any) => { console.error(error); process.exitCode = 1; });
"""


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("destination", type=Path, help="A new directory for generated sources")
    prepare(parser.parse_args().destination)
