// Shared cross-runtime micro-benchmark harness.
//
// Runs on the SharpTS interpreter, the SharpTS compiler, Node.js, and Bun, so
// the timing methodology is identical everywhere. Uses `performance.now()`
// (sub-microsecond, monotonic) instead of `Date.now()` (~1ms granular) so that
// fast cases are no longer quantized to zero.
//
// Each call is measured by auto-batching: the harness grows an inner repeat
// count until two consecutive batches at the same size span >= 1ms each
// (above the timer's noise floor), then samples to a time budget and reports
// the per-call mean, min, and sample standard deviation.
//
// Cases may provide an expected numeric result. Validation runs before and
// after sampling, outside the timed region, so optimized-code miscompilations
// fail the workload without charging correctness checks to the measurement.
//
// Output line (consumed by the cross-runtime PowerShell tools):
//   BENCH:<name>:<param>:<meanMs>:<minMs>:<stdevMs>:<samples>:<inner>:<sampledMs>

import { performance } from "perf_hooks";

function budget(name: string, fallback: number, allowZero: boolean): number {
    const raw = process.env[name];
    if (raw === undefined) return fallback;
    const value: number = Number(raw);
    if (raw.trim() === "" || !Number.isFinite(value) || value > 60000 ||
        (allowZero ? value < 0 : value <= 0)) {
        throw new Error(name + " must be " + (allowZero ? "nonnegative" : "positive") + " and at most 60000 ms");
    }
    return value;
}

const WARMUP_CAP_MS: number = budget("SHARPTS_BENCH_WARMUP_MS", 100, true);
const SLOW_CALL_MS: number = 100; // independent of configurable warmup
const MIN_SAMPLE_MS: number = 1;     // grow the inner batch until a sample spans this
const BUDGET_MS: number = budget("SHARPTS_BENCH_SAMPLE_MS", 300, false);
const MIN_SAMPLES: number = 8;       // sample floor (for a meaningful stdev)...
const HARD_CAP_MS: number = Math.max(2000, BUDGET_MS);
const MAX_SAMPLES: number = 100000;
const MAX_INNER: number = 1 << 24;
const OUTPUT_SCALE: number = 10000000; // seven decimal places in milliseconds (0.1 ns)
const requestedCase = process.env.SHARPTS_BENCH_CASE;
const requestedParam = process.env.SHARPTS_BENCH_PARAM;
export const listCases: boolean = process.env.SHARPTS_BENCH_LIST_CASES === "1";

// Workloads with expensive setup should consult this before creating their fixtures.
export function shouldRunCase(name: string, param: number): boolean {
    return (!requestedCase || requestedCase === name) &&
        (!requestedParam || requestedParam === "" + param);
}

function round(x: number): number {
    return Math.round(x * OUTPUT_SCALE) / OUTPUT_SCALE;
}

function validateExpected(name: string, param: number, actual: number, expected?: number): void {
    if (expected !== undefined && actual !== expected) {
        throw new Error(
            "Benchmark checksum mismatch for " + name + "(" + param + "): expected " +
            expected + ", received " + actual,
        );
    }
}

// `fn` returns a number that is accumulated into a guard so neither the
// interpreter nor the compiler can dead-code-eliminate the measured work.
export function bench(name: string, param: number, fn: () => number, expected?: number): void {
    if (listCases) {
        console.log("BENCH_CASE:" + name);
        return;
    }
    if (!shouldRunCase(name, param)) {
        return;
    }
    let guard: number = 0;
    const samples: number[] = [];
    let total: number = 0;
    let inner: number = 1;

    if (expected !== undefined) {
        const validationResult: number = fn();
        validateExpected(name, param, validationResult, expected);
        guard = guard + validationResult;
    }

    // Discard a cold probe, then give every runtime the same time-bounded warmup.
    // Previously a first call over WARMUP_CAP_MS was retained as sample zero and
    // skipped warmup entirely. That made slow interpreter cases measure startup
    // while fast JIT cases measured steady state.
    guard = guard + fn();
    if (WARMUP_CAP_MS > 0) {
        const warmStart: number = performance.now();
        do {
            guard = guard + fn();
        } while (performance.now() - warmStart < WARMUP_CAP_MS);
    }

    // This post-warmup probe selects single-call sampling versus auto-batching,
    // but is itself discarded so both branches start with fresh observations.
    const probeStart: number = performance.now();
    guard = guard + fn();
    const firstMs: number = performance.now() - probeStart;

    if (firstMs >= SLOW_CALL_MS) {
        // Confirm the slow route with the first observation. If only the probe
        // stalled, fall back to calibration. Truly slow cases pay no extra call.
        while (samples.length < MAX_SAMPLES) {
            if (total >= HARD_CAP_MS) {
                break;
            }
            if (total >= BUDGET_MS && samples.length >= MIN_SAMPLES) {
                break;
            }
            const t0: number = performance.now();
            guard = guard + fn();
            const elapsed: number = performance.now() - t0;
            if (samples.length === 0 && elapsed < MIN_SAMPLE_MS) {
                break;
            }
            samples.push(elapsed);
            total = total + elapsed;
        }
    }
    if (samples.length === 0) {
        // A one-off stall (especially on first entering the loop) can exceed
        // the target even for a tiny workload. Retry only a qualifying size.
        let reachedTarget: boolean = false;
        while (inner < MAX_INNER) {
            const c0: number = performance.now();
            for (let k: number = 0; k < inner; k++) {
                guard = guard + fn();
            }
            const dc: number = performance.now() - c0;
            if (dc < MIN_SAMPLE_MS) {
                inner = inner * 2;
                reachedTarget = false;
            } else if (reachedTarget) {
                break;
            } else {
                reachedTarget = true;
            }
        }

        while (samples.length < MAX_SAMPLES) {
            const t0: number = performance.now();
            for (let k: number = 0; k < inner; k++) {
                guard = guard + fn();
            }
            const elapsed: number = performance.now() - t0;
            samples.push(elapsed / inner);
            total = total + elapsed;

            if (total >= HARD_CAP_MS) {
                break;
            }
            if (total >= BUDGET_MS && samples.length >= MIN_SAMPLES) {
                break;
            }
        }
    }

    // Mean / min / sample standard deviation over the per-call samples.
    let sum: number = 0;
    let min: number = samples[0];
    for (let i: number = 0; i < samples.length; i++) {
        sum = sum + samples[i];
        if (samples[i] < min) {
            min = samples[i];
        }
    }
    const mean: number = sum / samples.length;

    let varSum: number = 0;
    for (let i: number = 0; i < samples.length; i++) {
        const d: number = samples[i] - mean;
        varSum = varSum + d * d;
    }
    const stdev: number = samples.length > 1 ? Math.sqrt(varSum / (samples.length - 1)) : 0;

    // Re-check after the workload has reached optimized steady state. This is
    // deliberately outside every measured sample.
    if (expected !== undefined) {
        const validationResult: number = fn();
        validateExpected(name, param, validationResult, expected);
        guard = guard + validationResult;
    }

    // Anti-dead-code-elimination: force `guard` to be observably used.
    if (guard === -1) {
        console.log("guard:" + guard);
    }

    console.log(
        "BENCH:" + name + ":" + param + ":" + round(mean) + ":" + round(min) + ":" +
        round(stdev) + ":" + samples.length + ":" + inner + ":" + round(total),
    );
}

// Async counterpart to `bench`. Each invocation is awaited inside the timed
// region so the result includes promise creation, continuation scheduling, and
// settlement rather than only the synchronous prefix before the first await.
// Fast async functions are auto-batched with sequential awaits; this preserves
// deterministic checksums and avoids introducing Promise.all into every probe.
export async function benchAsync(
    name: string,
    param: number,
    fn: () => Promise<number>,
    expected?: number,
): Promise<void> {
    if (listCases) {
        console.log("BENCH_CASE:" + name);
        return;
    }
    if (!shouldRunCase(name, param)) {
        return;
    }

    let guard: number = 0;
    const samples: number[] = [];
    let total: number = 0;
    let inner: number = 1;

    if (expected !== undefined) {
        const validationResult: number = await fn();
        validateExpected(name, param, validationResult, expected);
        guard = guard + validationResult;
    }

    // Keep the async methodology identical to the synchronous path: discard the
    // cold call, warm every runtime, and discard the post-warmup routing probe.
    guard = guard + await fn();
    if (WARMUP_CAP_MS > 0) {
        const warmStart: number = performance.now();
        do {
            guard = guard + await fn();
        } while (performance.now() - warmStart < WARMUP_CAP_MS);
    }

    const probeStart: number = performance.now();
    guard = guard + await fn();
    const firstMs: number = performance.now() - probeStart;

    if (firstMs >= SLOW_CALL_MS) {
        while (samples.length < MAX_SAMPLES) {
            if (total >= HARD_CAP_MS) {
                break;
            }
            if (total >= BUDGET_MS && samples.length >= MIN_SAMPLES) {
                break;
            }
            const t0: number = performance.now();
            guard = guard + await fn();
            const elapsed: number = performance.now() - t0;
            if (samples.length === 0 && elapsed < MIN_SAMPLE_MS) {
                break;
            }
            samples.push(elapsed);
            total = total + elapsed;
        }
    }
    if (samples.length === 0) {
        // Match bench's confirmation rule, keeping all awaits sequential.
        let reachedTarget: boolean = false;
        while (inner < MAX_INNER) {
            const c0: number = performance.now();
            for (let k: number = 0; k < inner; k++) {
                guard = guard + await fn();
            }
            const dc: number = performance.now() - c0;
            if (dc < MIN_SAMPLE_MS) {
                inner = inner * 2;
                reachedTarget = false;
            } else if (reachedTarget) {
                break;
            } else {
                reachedTarget = true;
            }
        }

        while (samples.length < MAX_SAMPLES) {
            const t0: number = performance.now();
            for (let k: number = 0; k < inner; k++) {
                guard = guard + await fn();
            }
            const elapsed: number = performance.now() - t0;
            samples.push(elapsed / inner);
            total = total + elapsed;

            if (total >= HARD_CAP_MS) {
                break;
            }
            if (total >= BUDGET_MS && samples.length >= MIN_SAMPLES) {
                break;
            }
        }
    }

    let sum: number = 0;
    let min: number = samples[0];
    for (let i: number = 0; i < samples.length; i++) {
        sum = sum + samples[i];
        if (samples[i] < min) {
            min = samples[i];
        }
    }
    const mean: number = sum / samples.length;

    let varSum: number = 0;
    for (let i: number = 0; i < samples.length; i++) {
        const d: number = samples[i] - mean;
        varSum = varSum + d * d;
    }
    const stdev: number = samples.length > 1 ? Math.sqrt(varSum / (samples.length - 1)) : 0;

    if (expected !== undefined) {
        const validationResult: number = await fn();
        validateExpected(name, param, validationResult, expected);
        guard = guard + validationResult;
    }

    if (guard === -1) {
        console.log("guard:" + guard);
    }

    console.log(
        "BENCH:" + name + ":" + param + ":" + round(mean) + ":" + round(min) + ":" +
        round(stdev) + ":" + samples.length + ":" + inner + ":" + round(total),
    );
}
