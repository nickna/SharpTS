// Compare sequential callback awaits with loops that await the same Promise
// directly. The last four timings are per batch of n awaits (#4325, #4326).
import { benchAsync } from "../scripts/lib/bench.ts";

const ready = Promise.resolve(99);

async function result(n: number) { return n - 1; }
function read() { return ready; }

async function direct(n: number) {
    let count = 0;
    for (let i = 0; i < n; i++) count = count + await ready;
    return count;
}

async function compound(n: number) {
    let count = 0;
    for (let i = 0; i < n; i++) count += await ready;
    return count;
}

async function alias(n: number) {
    const p = ready;
    let count = 0;
    for (let i = 0; i < n; i++) count = count + await p;
    return count;
}

async function local(n: number) {
    const p = Promise.resolve(99);
    let count = 0;
    for (let i = 0; i < n; i++) count = count + await p;
    return count;
}

async function main() {
    const n = 100;
    await benchAsync("await-fresh-result", n, () => result(n), n - 1);
    await benchAsync("await-shared-arrow", n, () => ready, 99);
    await benchAsync("await-shared-named", n, read, 99);
    await benchAsync("await-shared-direct", n, () => direct(n), n * 99);
    await benchAsync("await-shared-compound", n, () => compound(n), n * 99);
    await benchAsync("await-shared-alias", n, () => alias(n), n * 99);
    await benchAsync("await-local", n, () => local(n), n * 99);
}

main();
