// The first case observes only fulfillment. The second must expose fresh
// Promise identities, even though every invocation returns the same value.
import { benchAsync } from "../scripts/lib/bench.ts";

async function empty() { return null; }

async function awaitNull(n: number): Promise<number> {
    let count = 0;
    for (let i = 0; i < n; i++) {
        if ((await empty()) === null) count++;
    }
    return count;
}

async function compareNullPromises(n: number): Promise<number> {
    let count = 0;
    for (let i = 0; i < n; i++) {
        if (empty() !== empty()) count++;
    }
    return count;
}

async function main(): Promise<void> {
    const n = 100;
    await benchAsync("await-null", n, () => awaitNull(n), n);
    await benchAsync("compare-null-promises", n, () => compareNullPromises(n), n);
}

main();
