// Each case reads or writes a live field 100 times. Run Node with --experimental-transform-types.
import { bench } from "../scripts/lib/bench.ts";

const one = Promise.resolve(1);
const two = Promise.resolve(2);
class Holder {
    p: Promise<number> = one;
    read() { return this.p; }
    matches(n: number) {
        let count = 0;
        for (let i = 0; i < n; i++) if (this.p === one) count++;
        return count;
    }
}
class Job {
    p: Promise<number>;
    constructor(p: Promise<number>) { this.p = p; }
}
class Bag {
    constructor(public p: Promise<number>) {}
}

const h = new Holder();
const published = [h];
const alias = published[0];
let current = h;
const job = new Job(one);
const bag = new Bag(one);

function publishedRead(n: number) {
    let count = 0;
    for (let i = 0; i < n; i++) if (h.p === one) count++;
    return count;
}

function publishedMethod(n: number) {
    let count = 0;
    for (let i = 0; i < n; i++) if (alias.read() === one) count++;
    return count;
}

function mutableRead(n: number) {
    let count = 0;
    for (let i = 0; i < n; i++) if (current.p === one) count++;
    return count;
}

function lastRead(n: number) {
    let last = two;
    for (let i = 0; i < n; i++) last = current.p;
    return last === one ? 1 : 0;
}

function argument(obj: Holder, expected: Promise<number>, n: number) {
    let count = 0;
    for (let i = 0; i < n; i++) if (obj.p === expected) count++;
    return count;
}

function assigned(n: number) {
    let count = 0;
    for (let i = 0; i < n; i++) if (job.p === one) count++;
    return count;
}

function mutableReplace(n: number) {
    let count = 0;
    for (let i = 0; i < n; i++) {
        current.p = (i & 1) === 0 ? two : one;
        if (current.p === two) count++;
    }
    return count;
}

function aliasReplace(n: number) {
    let count = 0;
    for (let i = 0; i < n; i++) {
        h.p = (i & 1) === 0 ? two : one;
        if (alias.p === two) count++;
    }
    return count;
}

function argumentReplace(obj: Bag, a: Promise<number>, b: Promise<number>, n: number) {
    let count = 0;
    for (let i = 0; i < n; i++) {
        obj.p = (i & 1) === 0 ? a : b;
        if (obj.p === a) count++;
    }
    return count;
}

function finalValue(n: number) {
    for (let i = 0; i < n; i++) job.p = (i & 1) === 0 ? two : one;
    return job.p === one ? 1 : 0;
}

function main() {
    const n = 100;
    current = published[0];
    bench("published-read", n, () => publishedRead(n), n);
    bench("published-method", n, () => publishedMethod(n), n);
    bench("mutable-read", n, () => mutableRead(n), n);
    bench("last-read", n, () => lastRead(n), 1);
    bench("argument-read", n, () => argument(h, one, n), n);
    bench("this-read", n, () => h.matches(n), n);
    bench("assigned-read", n, () => assigned(n), n);
    bench("mutable-replace", n, () => mutableReplace(n), n / 2);
    bench("alias-replace", n, () => aliasReplace(n), n / 2);
    bench("argument-replace", n, () => argumentReplace(bag, two, one, n), n / 2);
    bench("final-value", n, () => finalValue(n), 1);
    if (alias.p !== one || bag.p !== one || job.p !== one) throw new Error("wrong final reference");
}
main();
