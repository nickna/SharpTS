// Reset the same Promise array through less specific TypeScript views.
// Keep the original binding so each refill can check the stored reference.
import { bench } from "../scripts/lib/bench.ts";

const one = Promise.resolve(1);
const two = Promise.resolve(1);
type Log = Promise<number>[];
type Sink = { length: number; push(p: Promise<number>): number };

function exercise<T extends Log>(key: "length", prefix: string, zero: 0 | 1, original: T,
    dynamic: any, structural: Sink, union: Log | Sink, erased: unknown[]) {
    const n = 100;
    const log: Log = original;
    bench("dynamic", n, () => {
        for (let i = 0; i < n; i++) dynamic[key] = 0;
        return log.length;
    }, 0);
    bench("structural", n, () => {
        for (let i = 0; i < n; i++) structural[key] = 0;
        return log.length;
    }, 0);
    bench("union", n, () => {
        for (let i = 0; i < n; i++) union[key] = 0;
        return log.length;
    }, 0);
    bench("erased", n, () => {
        for (let i = 0; i < n; i++) erased[key] = 0;
        return log.length;
    }, 0);
    bench("generic", n, () => {
        for (let i = 0; i < n; i++) original[key] = 0;
        return log.length;
    }, 0);
    bench("union-size", n, () => {
        for (let i = 0; i < n; i++) log[key] = zero;
        return log.length;
    }, 0);
    bench("computed-string", n, () => {
        for (let i = 0; i < n; i++) dynamic[prefix + "gth"] = 0;
        return log.length;
    }, 0);
    bench("observed", n, () => {
        let total = 0;
        for (let i = 0; i < n; i++) total += (structural[key] = zero);
        return total + log.length;
    }, 0);
    bench("refill-dynamic", n, () => {
        for (let i = 0; i < n; i++) {
            dynamic[key] = 0;
            dynamic.push((i & 1) === 0 ? one : two);
        }
        return log[0] === two ? log.length : 0;
    }, 1);
    bench("refill-structural", n, () => {
        for (let i = 0; i < n; i++) {
            structural[key] = 0;
            structural.push((i & 1) === 0 ? one : two);
        }
        return log[0] === two ? log.length : 0;
    }, 1);
    bench("refill-union", n, () => {
        for (let i = 0; i < n; i++) {
            union[key] = 0;
            union.push((i & 1) === 0 ? one : two);
        }
        return log[0] === two ? log.length : 0;
    }, 1);
    bench("refill-erased", n, () => {
        for (let i = 0; i < n; i++) {
            erased[key] = 0;
            erased.push((i & 1) === 0 ? one : two);
        }
        return log[0] === two ? log.length : 0;
    }, 1);
    bench("refill-generic", n, () => {
        for (let i = 0; i < n; i++) {
            original[key] = 0;
            original.push((i & 1) === 0 ? one : two);
        }
        return log[0] === two ? log.length : 0;
    }, 1);
}
const items: Log = [one];
exercise("length", "len", 0, items, items, items, items, items);

class Holder { p: Promise<number> = one; }
const h = new Holder();

function read(append: (p: Promise<number>) => void, n: number) {
    for (let i = 0; i < n; i++) append(h.p);
}
function replace(append: (p: Promise<number>) => void, n: number) {
    for (let i = 0; i < n; i++) {
        h.p = (i & 1) === 0 ? two : one;
        append(h.p);
    }
}
function batch(key: "length", alias: any, log: Log) {
    const n = 100;
    const append = (p: Promise<number>) => { alias.push(p); };
    bench("callback-read", n, () => {
        alias[key] = 0;
        read(append, n);
        return log[0] === one && log[n - 1] === one ? log.length : 0;
    }, n);
    bench("callback-replace", n, () => {
        alias[key] = 0;
        replace(append, n);
        return log[0] === two && log[n - 1] === one ? log.length : 0;
    }, n);
}
batch("length", items, items);
