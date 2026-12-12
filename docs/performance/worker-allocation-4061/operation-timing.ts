import { createWorkerPool } from "../../../benchmarks/cross-runtime/scripts/lib/worker-pool.ts";
import { allocationChecksum } from "../../../benchmarks/cross-runtime/scripts/workers/allocation-kernel.ts";
import { expectedAllocationChecksum } from "../../../benchmarks/cross-runtime/scripts/workers/allocation-expected.ts";

function stamp(): number {
    const t: number[] = process.hrtime();
    return t[0] * 1000 + t[1] / 1000000;
}

async function main(): Promise<void> {
    const mode: string = process.env.PROBE_MODE || "worker";
    const items: number = Number(process.env.PROBE_ITEMS || "20000");
    const warm: number = Number(process.env.PROBE_WARM || "2000");
    const trials: number = Number(process.env.PROBE_TRIALS || "4000");
    if ((mode !== "worker" && mode !== "direct") || !Number.isInteger(items) || items < 0 ||
        !Number.isInteger(warm) || warm < 0 || !Number.isInteger(trials) || trials < 1) {
        throw new Error("invalid profile parameters");
    }
    const count: number = warm + trials;
    const starts = new Float64Array(count);
    const ends = new Float64Array(count);
    const expected: number = expectedAllocationChecksum(0, items);
    if (mode === "worker") {
        const workerPath = process.cwd() + "/benchmarks/cross-runtime/scripts/workers/allocation-worker.ts";
        const pool: any = createWorkerPool(1, workerPath);
        try {
            await pool.ready;
            for (let i = 0; i < count; i++) {
                const s: number = stamp();
                const result: number = await pool.run(items);
                const e: number = stamp();
                if (result !== expected) throw new Error("checksum: " + result);
                starts[i] = s;
                ends[i] = e;
            }
        } finally { await pool.close(); }
    } else {
        for (let i = 0; i < count; i++) {
            const s: number = stamp();
            const result: number = allocationChecksum(0, items);
            const e: number = stamp();
            if (result !== expected) throw new Error("checksum: " + result);
            starts[i] = s;
            ends[i] = e;
        }
    }
    console.log("meta," + mode + "," + items + "," + warm + "," + trials + "," + expected);
    for (let j = 0; j < count; j++) {
        console.log("op," + (j - warm) + "," + starts[j] + "," + ends[j]);
    }
}
main().catch((error: any) => { console.error(error); process.exitCode = 1; });
