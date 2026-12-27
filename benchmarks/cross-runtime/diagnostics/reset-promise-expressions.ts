// Computed length writes where the base or the assigned zero is an expression.
// Keep method lookup and reference identity observable in the refill cases.
import { bench } from "../scripts/lib/bench.ts";

const one = Promise.resolve(1);
const two = Promise.resolve(1);
class Holder {
    log: Promise<number>[] = [];
    get entries(): Promise<number>[] { return this.log; }
}
let calls = 0;
function target(holder: Holder): Promise<number>[] {
    calls++;
    return holder.log;
}
function size(): number {
    calls++;
    return 0;
}

function exercise(key: "length", zero: number) {
    const n = 100;
    const holder = new Holder();
    const log = holder.log;
    const logs = [log, [one]];
    bench("field", n, () => {
        for (let i = 0; i < n; i++) holder.log[key] = 0;
        return log.length;
    }, 0);
    bench("getter", n, () => {
        for (let i = 0; i < n; i++) holder.entries[key] = 0;
        return log.length;
    }, 0);
    bench("indexed", n, () => {
        for (let i = 0; i < n; i++) logs[i & 1][key] = 0;
        return log.length + logs[1].length;
    }, 0);
    bench("receiver-call", n, () => {
        const start = calls;
        for (let i = 0; i < n; i++) target(holder)[key] = 0;
        return calls - start + log.length;
    }, n);
    bench("size-parameter", n, () => {
        for (let i = 0; i < n; i++) log[key] = zero;
        return log.length;
    }, 0);
    bench("size-call", n, () => {
        const start = calls;
        for (let i = 0; i < n; i++) log[key] = size();
        return calls - start + log.length;
    }, n);
    bench("observed-size", n, () => {
        let total = 0;
        for (let i = 0; i < n; i++) total += (holder.log[key] = zero);
        return total + log.length;
    }, 0);
    bench("refill-field", n, () => {
        for (let i = 0; i < n; i++) {
            holder.log[key] = zero;
            holder.log.push((i & 1) === 0 ? one : two);
        }
        return log[0] === two ? log.length : 0;
    }, 1);
    bench("refill-getter", n, () => {
        const start = calls;
        for (let i = 0; i < n; i++) {
            holder.entries[key] = size();
            holder.entries.push((i & 1) === 0 ? one : two);
        }
        return log[0] === two && log.length === 1 ? calls - start : 0;
    }, n);
}
exercise("length", 0);
