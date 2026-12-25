// Isolate the work in retained-promises.ts's retain-same case (#4323).
import { bench, benchAsync } from "../scripts/lib/bench.ts";

async function empty() { return null; }
const shared = empty();
let published: Promise<null>[] = [];

function fill(n: number): number {
    const items: Promise<null>[] = [];
    for (let i = 0; i < n; i++) items[i] = shared;
    published = items;
    return items.length;
}

function scan(n: number): number {
    const items = published;
    let count = 0;
    for (let i = 1; i < n; i++) {
        if (items[i] === items[i - 1]) count++;
    }
    return count;
}

async function result(n: number): Promise<number> { return n - 1; }

async function main(): Promise<void> {
    const n = 100;
    fill(n);
    bench("shared-fill", n, () => fill(n), n);
    // Check the actual array outside the timed region, including when only
    // the scan was selected and the fill benchmark was skipped.
    if (published.length !== n || published[0] !== shared || new Set(published).size !== 1) {
        throw new Error("Expected every slot to hold the original Promise");
    }
    bench("shared-scan", n, () => scan(n), n - 1);
    await benchAsync("shared-async-return", n, () => result(n), n - 1);
}

main();
