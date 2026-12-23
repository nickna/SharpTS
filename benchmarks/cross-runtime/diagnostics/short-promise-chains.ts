// Use SHARPTS_BENCH_PARAM=10 to isolate the short-chain comparison (#4277).
// Keep these diagnostics outside the standard cross-runtime snapshot.
import { promiseThenChain } from "../scripts/lib/algorithms.ts";
import { benchAsync } from "../scripts/lib/bench.ts";

async function thenLiteral(n: number): Promise<number> {
    let chain: Promise<number> = Promise.resolve(0);
    for (let i: number = 0; i < n; i++)
        chain = chain.then((sum: number): number => sum + 1);
    return await chain;
}

async function awaitReady(n: number): Promise<number> {
    const ready = Promise.resolve(7);
    let sum: number = 0;
    for (let i: number = 0; i < n; i++) sum = sum + await ready;
    return sum;
}

// Measure the harness and caller's await with no work inside the callee.
async function returnInput(n: number): Promise<number> {
    return n;
}

async function main(): Promise<void> {
    const sizes: number[] = [0, 1, 2, 10, 1000];
    for (let p: number = 0; p < sizes.length; p++) {
        const n: number = sizes[p];
        await benchAsync("then-literal", n, () => thenLiteral(n), n);
        await benchAsync("then-capture", n, () => promiseThenChain(n), n * (n - 1) / 2);
        await benchAsync("await-ready", n, () => awaitReady(n), 7 * n);
        await benchAsync("return-input", n, () => returnInput(n), n);
    }
}

main();
