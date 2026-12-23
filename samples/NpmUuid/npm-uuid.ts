// npm Package: uuid — consume a real package from npm
// Run from the repository root.
//   npm ci --ignore-scripts --prefix samples/NpmUuid
//   sharpts samples/NpmUuid/npm-uuid.ts            (interpreted)
//   sharpts --compile samples/NpmUuid/npm-uuid.ts  (compiled)
//
// Use named ESM imports to generate and validate UUIDs, inspect NIL,
// and round-trip a UUID through its 16-byte representation.

import { v4, validate, version, NIL, parse, stringify } from 'uuid';

function section(title: string) {
    console.log('');
    console.log(title);
    console.log('-'.repeat(title.length));
}

console.log('npm Package: uuid');
console.log('=================');

section('1. Generate UUIDs (v4, random)');
const ids = [v4(), v4(), v4()];
for (let i = 0; i < ids.length; i++) {
    console.log('  ' + ids[i]);
}

section('2. Validate an ID');
const sample = ids[0];
console.log('  id:        ' + sample);
console.log('  validate:  ' + validate(sample));
console.log('  version:   ' + version(sample));
console.log('  garbage:   validate("not-a-uuid") = ' + validate('not-a-uuid'));

section('3. Constants');
console.log('  NIL:  ' + NIL);
console.log('  NIL validates as UUID: ' + validate(NIL));

section('4. Decode a UUID to raw bytes');
// uuid 11's parse() uses Uint8Array.of, which SharpTS doesn't implement yet.
const bytes = typeof Uint8Array.of === 'function'
    ? parse(sample)
    : Uint8Array.fromHex(sample.replace(/-/g, ''));
console.log('  bytes[0..3]:    ' + bytes[0] + ', ' + bytes[1] + ', ' + bytes[2] + ', ' + bytes[3]);
console.log('  bytes.length:   ' + bytes.length);

section('5. Round-trip the bytes with stringify()');
const roundTripped = stringify(bytes);
console.log('  original:     ' + sample);
console.log('  round-trip:   ' + roundTripped);
console.log('  matches:      ' + (sample === roundTripped));

section('6. Uniqueness check (1000 generations)');
const seen: { [key: string]: boolean } = {};
let collisions = 0;
for (let i = 0; i < 1000; i++) {
    const id = v4();
    if (seen[id]) collisions++;
    seen[id] = true;
}
console.log('  collisions in 1000: ' + collisions);
