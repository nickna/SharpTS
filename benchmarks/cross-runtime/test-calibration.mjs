// node --experimental-strip-types --no-warnings --test benchmarks/cross-runtime/test-calibration.mjs
import assert from 'node:assert/strict';
import { performance } from 'node:perf_hooks';
import { test } from 'node:test';

for (const key of Object.keys(process.env)) {
    if (key.startsWith('SHARPTS_BENCH_')) delete process.env[key];
}
process.env.SHARPTS_BENCH_WARMUP_MS = '0';
process.env.SHARPTS_BENCH_SAMPLE_MS = '8';
const { bench, benchAsync } = await import('./scripts/lib/bench.ts');

// Advance only when the workload runs. Binary fractions make the 1 ms
// boundary exact, even after a simulated scheduling delay.
async function measure(t, run, duration, delays = {}) {
    let now = 0;
    let calls = 0;
    t.mock.method(performance, 'now', () => now);
    const log = t.mock.method(console, 'log', () => {});
    function work() {
        now += duration + (delays[++calls] ?? 0);
        return 55;
    }
    await run('tiny', 10, run === bench ? work : async () => work(), 55);
    assert.equal(log.mock.callCount(), 1);
    return { line: log.mock.calls[0].arguments[0], calls };
}

for (const run of [bench, benchAsync]) {
    // With zero warmup the first three calls validate, probe cold, then route.
    for (const [scenario, delays] of [
        ['steady workload', {}],
        ['stalled routing probe', { 3: 125 }],
        ['stalled first batch', { 4: 2 }],
        ['stalled four-call batch', { 7: 2 }],
        ['separate stalls at adjacent sizes', { 4: 2, 6: 2 }],
    ]) {
        test(`${run.name} calibrates a tiny workload with ${scenario}`, async t => {
            const { line } = await measure(t, run, 1 / 512, delays);
            assert.equal(line, 'BENCH:tiny:10:0.0019531:0.0019531:0:8:512:8');
        });
    }

    test(`${run.name} accepts two trials exactly at the threshold`, async t => {
        const { line, calls } = await measure(t, run, 1);
        assert.equal(line, 'BENCH:tiny:10:1:1:0:8:1:8');
        assert.equal(calls, 14); // Two validations, two probes, two trials, eight samples.
    });

    test(`${run.name} samples slow calls individually without extra probes`, async t => {
        const { line, calls } = await measure(t, run, 125);
        assert.equal(line, 'BENCH:tiny:10:125:125:0:8:1:1000');
        assert.equal(calls, 12); // Two validations, two probes, eight samples.
    });
}
