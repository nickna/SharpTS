// Compare eight present elements with the same references spread over
// a sparse array. Every timed loop checks an observable result.
import { bench } from "../scripts/lib/bench.ts";

const p = Promise.resolve(42);
const q = Promise.resolve(42);
const n = 100;
function exercise(name: string, a: Promise<number>[], last: number) {
    bench(name + "-at", n, () => {
        let hits = 0;
        for (let i = 0; i < n; i++) if (a.at(-1) === q) hits++;
        return hits;
    }, n);
    bench(name + "-includes", n, () => {
        let hits = 0;
        for (let i = 0; i < n; i++) if (a.includes(q)) hits++;
        return hits;
    }, n);
    bench(name + "-forEach", n, () => {
        let hits = 0;
        for (let i = 0; i < n; i++) a.forEach(v => { if (v === q) hits++; });
        return hits;
    }, n);
    bench(name + "-map", n, () => {
        let hits = 0;
        for (let i = 0; i < n; i++) if (a.map(v => v)[last] === q) hits++;
        return hits;
    }, n);
    bench(name + "-keys", n, () => {
        let hits = 0;
        for (let i = 0; i < n; i++) hits += Object.keys(a).length;
        return hits;
    }, n * 8);
    bench(name + "-push-pop", n, () => {
        let hits = 0;
        for (let i = 0; i < n; i++) {
            a.push(p);
            if (a.pop() === p) hits++;
        }
        return hits + a.length;
    }, n + last + 1);
}

// The string case is also valid on builds predating Promise string coercion.
const words = ["a", "b", "c", "d", "e", "f", "g", "h"];
bench("dense-join-string", n, () => {
    let hits = 0;
    for (let i = 0; i < n; i++) hits += words.join("|").length;
    return hits;
}, n * 15);
exercise("dense", [p, p, p, p, p, p, p, q], 7);

if (process.env.SHARPTS_BENCH_DENSE_ONLY !== "1") {
    const log = [p, p, p, p, p, p, p];
    log[4096] = q;
    exercise("sparse", log, 4096);
    bench("sparse-join", n, () => {
        let hits = 0;
        for (let i = 0; i < n; i++) hits += log.join("|").length;
        return hits;
    }, n * (4096 + 8 * "[object Promise]".length));
}
