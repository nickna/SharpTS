// Separate fulfillment, immediate identity comparisons, and allocation of
// Promises that must stay independently observable after the call.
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

async function retainNullPromises(n: number): Promise<number> {
    const items: Promise<null>[] = [];
    for (let i = 0; i < n; i++) {
        items[i] = empty();
    }
    let count = 0;
    for (let i = 1; i < n; i++) {
        if (items[i] !== items[i - 1]) count++;
    }
    return count;
}

async function main(): Promise<void> {
    const n = 100;
    await benchAsync("await-null", n, () => awaitNull(n), n);
    await benchAsync("compare-null-promises", n, () => compareNullPromises(n), n);
    await benchAsync("retain-null-promises", n, () => retainNullPromises(n), n - 1);
}

main();
