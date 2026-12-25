// Keep first exposure separate from repeated scans through a live alias.
import { bench, benchAsync } from "../scripts/lib/bench.ts";

async function empty() { return null; }
let published: Promise<null>[] = [];

async function publish(n: number): Promise<number> {
    const items: Promise<null>[] = [];
    for (let i = 0; i < n; i++) items[i] = empty();
    published = items;
    let count = 0;
    for (let i = 1; i < n; i++) {
        if (items[i] !== items[i - 1]) count++;
    }
    return count;
}

function whole() { return published; }

function countPairs(n: number): number {
    const batch = published;
    let count = 0;
    for (let i = 1; i < n; i++) {
        if (batch[i] !== batch[i - 1]) count++;
    }
    return count;
}

function checkPairs(n: number): number {
    const batch = published;
    if (batch.length !== n) throw new Error("length");
    for (let i = 1; i < n; i++) {
        if (batch[i] === batch[i - 1]) throw new Error("identity");
    }
    return n - 1;
}

function countAlias(batch: Promise<null>[], n: number): number {
    let count = 0;
    for (let i = 1; i < n; i++) {
        if (batch[i] !== batch[i - 1]) count++;
    }
    return count;
}

function countByLength(): number {
    const batch = published;
    let count = 0;
    for (let i = 1; i < batch.length; i++) {
        if (batch[i] !== batch[i - 1]) count++;
    }
    return count;
}

async function main(): Promise<void> {
    const n = 100;
    await publish(n);
    const exposed = whole();
    if (new Set(exposed).size !== n) throw new Error("distinct tasks");
    bench("exposed-count", n, () => countPairs(n), n - 1);
    bench("exposed-check", n, () => checkPairs(n), n - 1);
    bench("exposed-alias", n, () => countAlias(exposed, n), n - 1);
    bench("exposed-length", n, () => countByLength(), n - 1);
    exposed[50] = exposed[49];
    bench("exposed-modified", n, () => countPairs(n), n - 2);
    await benchAsync("publish-and-expose", n, () => {
        const result = publish(n);
        const batch = whole();
        if (batch.length !== n || batch[0] === batch[n - 1]) throw new Error("publication");
        return result;
    }, n - 1);
}
main();
