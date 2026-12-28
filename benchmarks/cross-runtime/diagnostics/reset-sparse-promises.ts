// Reuse the array and recreate entries or holes on every iteration.
// Some writes die at the next reset. Others are observed or retained.
import { bench } from "../scripts/lib/bench.ts";

const first = Promise.resolve(7);
const second = Promise.resolve(7);
type Log = Promise<number>[];
let calls = 0;
function lengthKey(): "length" {
    calls++;
    return "length";
}

function exercise(key: "length", high: number, zero: number) {
    const n = 100;
    const log: Log = [];
    const alias: any = log;
    bench("small-gap", n, () => {
        for (let i = 0; i < n; i++) {
            log[8] = first;
            log[key] = 0;
        }
        return log.length;
    }, 0);
    bench("medium-gap", n, () => {
        for (let i = 0; i < n; i++) {
            log[64] = first;
            log[key] = 0;
        }
        return log.length;
    }, 0);
    bench("threshold", n, () => {
        for (let i = 0; i < n; i++) {
            log[1023] = first;
            log[key] = 0;
        }
        return log.length;
    }, 0);
    bench("far-index", n, () => {
        for (let i = 0; i < n; i++) {
            log[1000001] = first;
            log[key] = 0;
        }
        return log.length;
    }, 0);
    bench("variable-index", n, () => {
        for (let i = 0; i < n; i++) {
            log[high + i] = first;
            log[key] = 0;
        }
        return log.length;
    }, 0);
    bench("max-index", n, () => {
        for (let i = 0; i < n; i++) {
            log[4294967294] = second;
            log[key] = 0;
        }
        return log.length;
    }, 0);
    bench("length-only", n, () => {
        for (let i = 0; i < n; i++) {
            log.length = 4294967295;
            log[key] = 0;
        }
        return log.length;
    }, 0);
    bench("two-entries", n, () => {
        for (let i = 0; i < n; i++) {
            log[high] = first;
            log[high + 2] = second;
            log[key] = zero;
        }
        return log.length;
    }, 0);
    bench("dynamic-alias", n, () => {
        for (let i = 0; i < n; i++) {
            alias[high] = second;
            alias[key] = 0;
        }
        return log.length;
    }, 0);
    bench("observed", n, () => {
        let total = 0;
        for (let i = 0; i < n; i++) {
            log[high] = second;
            total += (log[key] = zero);
        }
        return total + log.length;
    }, 0);
    bench("key-call", n, () => {
        const start = calls;
        for (let i = 0; i < n; i++) {
            log[high] = first;
            log[lengthKey()] = 0;
        }
        return calls - start + log.length;
    }, n);
    bench("retained", n, () => {
        let hits = 0;
        for (let i = 0; i < n; i++) {
            log[high] = first;
            const saved = log[high];
            log[key] = 0;
            if (saved === first && saved !== second) hits++;
        }
        return hits + log.length;
    }, n);
    bench("refill", n, () => {
        for (let i = 0; i < n; i++) {
            log[high] = first;
            log[key] = 0;
            log.push((i & 1) === 0 ? first : second);
        }
        return log[0] === second && !(high in log) ? log.length : 0;
    }, 1);
}
exercise("length", 1000001, 0);
