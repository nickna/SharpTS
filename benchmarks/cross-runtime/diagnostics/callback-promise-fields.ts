// The observer is supplied at run time. Each invocation receives the current
// Promise, even when the previous invocation replaced the field.
import { bench } from "../scripts/lib/bench.ts";

const one = Promise.resolve(1);
const two = Promise.resolve(1);
class Holder {
    p: Promise<number> = one;
    read() { return this.p; }
}
const h = new Holder();
let last = two;
let previous = two;
let matches = 0;

function read(cb: (p: Promise<number>) => void, n: number) {
    for (let i = 0; i < n; i++) cb(h.p);
}
function method(cb: (p: Promise<number>) => void, n: number) {
    for (let i = 0; i < n; i++) cb(h.read());
}
function replace(cb: (p: Promise<number>) => void, n: number) {
    for (let i = 0; i < n; i++) {
        h.p = (i & 1) === 0 ? two : one;
        cb(h.p);
    }
}
function record(p: Promise<number>) {
    last = p;
    if (p === one) matches++;
}
function toggle(p: Promise<number>) {
    if (p === one) {
        h.p = two;
        matches++;
    } else {
        h.p = one;
    }
}
function history(p: Promise<number>) {
    previous = last;
    last = p;
}
function forward(p: Promise<number>) {
    history(p);
}

// Test a publishing closure and a validator whose exception stops the loop.
function publisher() {
    return (p: Promise<number>) => { last = p; };
}
function validator(a: Promise<number>, b: Promise<number>) {
    return (p: Promise<number>) => {
        if (p !== a && p !== b) throw new Error("wrong Promise");
    };
}
// An observer that retains its previous input in a private binding.
function windowObserver() {
    let prior = two;
    return (p: Promise<number>) => {
        previous = prior;
        prior = p;
    };
}

function main() {
    const n = 100;
    bench("callback-read", n, () => {
        matches = 0;
        read(record, n);
        return matches;
    }, n);
    bench("callback-method", n, () => {
        matches = 0;
        method(record, n);
        return matches;
    }, n);
    bench("callback-replace", n, () => {
        matches = 0;
        replace(record, n);
        return matches;
    }, n / 2);
    bench("callback-toggle", n, () => {
        matches = 0;
        read(toggle, n);
        return matches;
    }, n / 2);
    if (h.p !== one) throw new Error("wrong field");
    bench("history-read", n, () => {
        read(history, n);
        return last === one && previous === one ? 1 : 0;
    }, 1);
    bench("history-replace", n, () => {
        replace(history, n);
        return last === one && previous === two ? 1 : 0;
    }, 1);
    bench("forward-read", n, () => {
        read(forward, n);
        return last === one && previous === one ? 1 : 0;
    }, 1);
    bench("forward-replace", n, () => {
        replace(forward, n);
        return last === one && previous === two ? 1 : 0;
    }, 1);
    const publish = publisher();
    const validate = validator(one, two);
    bench("closure-read", n, () => {
        last = two;
        read(publish, n);
        return last === one ? 1 : 0;
    }, 1);
    bench("closure-replace", n, () => {
        last = two;
        replace(publish, n);
        return last === one ? 1 : 0;
    }, 1);
    bench("validate-read", n, () => {
        read(validate, n);
        return h.p === one ? 1 : 0;
    }, 1);
    bench("validate-replace", n, () => {
        replace(validate, n);
        return h.p === one ? 1 : 0;
    }, 1);
    const visit = windowObserver();
    bench("stateful-read", n, () => {
        read(visit, n);
        return previous === one ? 1 : 0;
    }, 1);
    bench("stateful-replace", n, () => {
        replace(visit, n);
        return previous === two ? 1 : 0;
    }, 1);
    // The previous input controls a conditional write to a separate output.
    let recent = two;
    const alternate = (p: Promise<number>) => {
        if (recent === one) previous = p;
        recent = p;
    };
    bench("dynamic-read", n, () => {
        previous = two;
        read(alternate, n);
        return previous === one ? 1 : 0;
    }, 1);
    bench("dynamic-replace", n, () => {
        previous = one;
        replace(alternate, n);
        return previous === two ? 1 : 0;
    }, 1);
    // The general dispatch path must run all calls. Every push is visible.
    const log: Promise<number>[] = [];
    const append = (p: Promise<number>) => { log.push(p); };
    bench("append-read", n, () => {
        log.length = 0;
        read(append, n);
        return log[0] === one && log[n - 1] === one ? log.length : 0;
    }, n);
    bench("append-replace", n, () => {
        log.length = 0;
        replace(append, n);
        return log[0] === two && log[n - 1] === one ? log.length : 0;
    }, n);
}
main();
