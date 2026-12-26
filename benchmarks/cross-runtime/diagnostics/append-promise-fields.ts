// Compare append callbacks that share the same field loop and differ in
// syntax or where they capture the array. Each log is reused across samples.
import { bench } from "../scripts/lib/bench.ts";

const one = Promise.resolve(1);
const two = Promise.resolve(1);
class Holder { p: Promise<number> = one; }
const h = new Holder();

function read(cb: (p: Promise<number>) => void, n: number) {
    for (let i = 0; i < n; i++) cb(h.p);
}
function replace(cb: (p: Promise<number>) => void, n: number) {
    for (let i = 0; i < n; i++) {
        h.p = (i & 1) === 0 ? two : one;
        cb(h.p);
    }
}

function exercise(name: string, log: Promise<number>[], append: (p: Promise<number>) => void) {
    const n = 100;
    bench(name + "-read", n, () => {
        log.length = 0;
        read(append, n);
        return log[0] === one && log[n - 1] === one ? log.length : 0;
    }, n);
    bench(name + "-replace", n, () => {
        log.length = 0;
        replace(append, n);
        return log[0] === two && log[n - 1] === one && h.p === one ? log.length : 0;
    }, n);
}

const globalLog: Promise<number>[] = [];
function record(p: Promise<number>) { globalLog.push(p); }
function make(log: Promise<number>[]) {
    return (p: Promise<number>) => { log.push(p); };
}
const makeArrow = (log: Promise<number>[]) => (p: Promise<number>) => log.push(p);

function main() {
    const local: Promise<number>[] = [];
    exercise("block", local, (p: Promise<number>) => { local.push(p); });
    exercise("concise", local, (p: Promise<number>) => local.push(p));
    exercise("void", local, (p: Promise<number>) => void local.push(p));
    exercise("expression", local, function(p: Promise<number>) { return local.push(p); });
    exercise("named", globalLog, record);
    function nested(p: Promise<number>) { local.push(p); }
    exercise("nested", local, nested);
    exercise("factory", local, make(local));
    exercise("arrow-factory", local, makeArrow(local));
    let current: Promise<number>[] = [];
    const save = (p: Promise<number>) => { current.push(p); };
    current = local;
    exercise("reassigned", local, save);
    exercise("indexed", local, (p: Promise<number>) => { local[local.length] = p; });
    exercise("bracket", local, (p: Promise<number>) => { local["push"](p); });
    const allocated = new Array<Promise<number>>();
    exercise("constructed", allocated, (p: Promise<number>) => { allocated.push(p); });
    // Select the fifth ordinary block callback at run time.
    const recorders = [
        (p: Promise<number>) => { local.push(p); },
        (p: Promise<number>) => { local.push(p); },
        (p: Promise<number>) => { local.push(p); },
        (p: Promise<number>) => { local.push(p); },
        (p: Promise<number>) => { local.push(p); }
    ];
    exercise("late", local, recorders[recorders.length - 1]);
}
main();
