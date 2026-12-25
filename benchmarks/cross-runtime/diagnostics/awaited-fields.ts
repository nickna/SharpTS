// Compare a live field read on every await with one read before the loop.
// Both timings are per batch of 100 awaits (#4329).
import { benchAsync } from "../scripts/lib/bench.ts";

const ready = Promise.resolve(1);
class Holder { p: Promise<any> = ready; }
const h = new Holder();

async function field(n: number) {
    let count = 0;
    for (let i = 0; i < n; i++) count += await h.p;
    return count;
}

async function alias(n: number) {
    const p = h.p;
    let count = 0;
    for (let i = 0; i < n; i++) count += await p;
    return count;
}

async function main() {
    const n = 100;
    if (h.p !== ready) throw new Error("identity");
    await benchAsync("field", n, () => field(n), n);
    await benchAsync("alias", n, () => alias(n), n);
}

main();
