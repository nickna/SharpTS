// Capture the limit separately in each iteration, after the producer resolves.
import { bench } from "../scripts/lib/bench.ts";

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

async function main() {
    for (const n of [8, 32, 1024]) {
        await publish(n);
        const all = whole();
        if (new Set(all).size !== n) throw new Error("distinct tasks");
        bench("scan-" + n, n, () => countPairs(n), n - 1);
    }
}
main();
