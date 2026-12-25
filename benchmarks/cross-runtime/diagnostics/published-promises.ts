// Vary how often the consumer reads the array published by the producer.
// The first observer must receive real, independently usable Promises.
import { benchAsync } from "../scripts/lib/bench.ts";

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

function observe(n: number): Promise<number> {
    const result = publish(n);
    const batch = published;
    if (batch.length !== n || batch[0] === batch[n - 1]) {
        throw new Error("Expected a fresh batch with distinct Promises");
    }
    return result;
}

function scan(n: number): Promise<number> {
    const result = publish(n);
    const batch = published;
    if (batch.length !== n) throw new Error("length");
    for (let i = 1; i < n; i++) {
        if (batch[i] === batch[i - 1]) throw new Error("identity");
    }
    return result;
}

async function main(): Promise<void> {
    const n = 100;
    await benchAsync("publish-read-every", n, () => observe(n), n - 1);
    let tick = 0;
    await benchAsync("publish-read-tenth", n, () => {
        tick++;
        if (tick % 10 === 0) return observe(n);
        return publish(n);
    }, n - 1);
    await benchAsync("publish-scan-all", n, () => scan(n), n - 1);
}
main();
