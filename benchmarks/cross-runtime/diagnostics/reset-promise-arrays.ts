// Each sample performs 100 resets on a reused ordinary Promise array.
// The refill cases rotate equal-valued Promises so reference identity is observable.
import { bench } from "../scripts/lib/bench.ts";

const first = Promise.resolve(1);
const second = Promise.resolve(1);
let calls = 0;
function lengthKey(): "length" {
    calls++;
    return "length";
}

function exercise(key: "length") {
    const n = 100;
    const log: Promise<number>[] = [];
    const alias = "length";
    const joined = ["len", "gth"].join("") as "length";
    bench("literal", n, () => {
        for (let i = 0; i < n; i++) log["length"] = 0;
        return log.length;
    }, 0);
    bench("alias", n, () => {
        for (let i = 0; i < n; i++) log[alias] = 0;
        return log.length;
    }, 0);
    bench("parameter", n, () => {
        for (let i = 0; i < n; i++) log[key] = 0;
        return log.length;
    }, 0);
    bench("joined", n, () => {
        for (let i = 0; i < n; i++) log[joined] = 0;
        return log.length;
    }, 0);
    bench("observed", n, () => {
        let sum = 0;
        for (let i = 0; i < n; i++) sum += (log[key] = 0);
        return sum + log.length;
    }, 0);
    bench("call", n, () => {
        const start = calls;
        for (let i = 0; i < n; i++) log[lengthKey()] = 0;
        return calls - start + log.length;
    }, n);
    bench("refill-parameter", n, () => {
        for (let i = 0; i < n; i++) {
            log[key] = 0;
            log.push((i & 1) === 0 ? first : second);
        }
        return log[0] === second ? log.length : 0;
    }, 1);
    bench("refill-call", n, () => {
        const start = calls;
        for (let i = 0; i < n; i++) {
            log[lengthKey()] = 0;
            log.push((i & 1) === 0 ? first : second);
        }
        return log[0] === second && log.length === 1 ? calls - start : 0;
    }, n);
}
exercise("length");
