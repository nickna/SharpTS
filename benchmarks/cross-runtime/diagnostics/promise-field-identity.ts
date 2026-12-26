// Synchronous identity checks on a captured instance, with an awaited control.
import { bench, benchAsync } from "../scripts/lib/bench.ts";

const one = Promise.resolve(1);
const two = Promise.resolve(2);
class Holder {
    p: Promise<number> = one;
    read() { return this.p; }
}
const h = new Holder();

function direct(n: number) {
    let count = 0;
    for (let i = 0; i < n; i++) if (h.p === one) count++;
    return count;
}

function method(n: number) {
    let count = 0;
    for (let i = 0; i < n; i++) if (h.read() === one) count++;
    return count;
}

function replace(n: number) {
    let count = 0;
    for (let i = 0; i < n; i++) {
        h.p = (i & 1) === 0 ? two : one;
        if (h.p === two) count++;
    }
    return count;
}

async function total(n: number) {
    let count = 0;
    for (let i = 0; i < n; i++) count += await h.p;
    return count;
}

async function main() {
    const n = 100;
    bench("field-read", n, () => direct(n), n);
    bench("field-method", n, () => method(n), n);
    bench("field-replace", n, () => replace(n), n / 2);
    await benchAsync("field-await", n, () => total(n), n);
}
main();
