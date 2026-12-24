// Controls for async-null.ts (#4308). Separate array access from fresh
// Promise creation and check identity after publishing the entire array.
import { benchAsync, listCases, shouldRunCase } from "../scripts/lib/bench.ts";

async function empty() { return null; }

const shared = empty();
let published: Promise<null>[] = [];

async function retainSame(n: number): Promise<number> {
    const items: Promise<null>[] = [];
    for (let i = 0; i < n; i++) {
        items[i] = shared;
    }
    let count = 0;
    for (let i = 1; i < n; i++) {
        if (items[i] === items[i - 1]) count++;
    }
    return count;
}

async function publishFresh(n: number): Promise<number> {
    const items: Promise<null>[] = [];
    for (let i = 0; i < n; i++) {
        items[i] = empty();
    }
    published = items;
    let count = 0;
    for (let i = 1; i < n; i++) {
        if (items[i] !== items[i - 1]) count++;
    }
    return count;
}

async function compareMirrored(n: number): Promise<number> {
    const items: Promise<null>[] = [];
    for (let i = 0; i < n; i++) {
        items[i] = empty();
    }
    let count = 0;
    for (let i = 1; i < n; i++) {
        if (items[i] !== items[n - i]) count++;
    }
    return count;
}

async function main(): Promise<void> {
    const n = 100;
    await benchAsync("retain-same", n, () => retainSame(n), n - 1);
    await benchAsync("retain-published", n, () => publishFresh(n), n - 1);
    // Check observability after publication outside the timed region.
    if (!listCases && shouldRunCase("retain-published", n)) {
        if (published.length !== n || new Set(published).size !== n) {
            throw new Error("Expected 100 distinct promises");
        }
        if ((await published[0]) !== null || (await published[n - 1]) !== null) {
            throw new Error("Expected null fulfillment");
        }
    }
    // Index 50 compares equal to itself, the other 98 pairs compare unequal.
    await benchAsync("retain-mirrored", n, () => compareMirrored(n), n - 2);
}

main();
