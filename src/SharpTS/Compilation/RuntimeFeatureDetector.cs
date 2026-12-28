using SharpTS.Parsing;
using SharpTS.Parsing.Visitors;
using SharpTS.TypeSystem;

namespace SharpTS.Compilation;

/// <summary>
/// Walks the parsed AST and produces a <see cref="RuntimeFeatureSet"/> recording
/// which categories of runtime helper types the program actually needs.
/// Used by <see cref="ILCompiler"/> to skip emitting unused machinery.
///
/// <para>
/// <b>Bias toward over-emitting.</b> Each feature flag starts <c>false</c> and
/// is flipped to <c>true</c> on any plausible AST trigger. We don't try to
/// prove the trigger is reachable or even type-correct — a literal mention of
/// <c>BroadcastChannel</c> as an identifier flips <see cref="RuntimeFeatureSet.UsesBroadcastChannel"/>
/// even if the surrounding context turns out to be dead code. False positives
/// just inflate the DLL slightly; false negatives produce <c>TypeLoadException</c>
/// at runtime, which is much worse.
/// </para>
///
/// <para><c>$Runtime</c> itself remains unconditional, but optional type and
/// method families within it are feature-gated.</para>
/// </summary>
public sealed partial class RuntimeFeatureDetector
{
    private readonly RuntimeFeatureSet _set;
    private bool _hasComputedPromiseReset;
    private readonly HashSet<BindingSymbol> _plainParameters = [];
    private readonly HashSet<BindingSymbol> _constantArrayViews = [];
    private readonly bool _nativeClassBodiesOnly;
    private readonly HashSet<string> _sourceFunctions = new(StringComparer.Ordinal);
    private readonly HashSet<string> _evalAliases = new(StringComparer.Ordinal) { "eval" };

    private bool IsPossibleEval(Expr expression) => expression switch
    {
        Expr.Variable variable => _evalAliases.Contains(variable.Name.Lexeme),
        Expr.Grouping grouping => IsPossibleEval(grouping.Expression),
        Expr.Comma comma => IsPossibleEval(comma.Right),
        _ => false
    };
    private readonly HashSet<string> _opaqueValueBindings = new(StringComparer.Ordinal);
    private readonly HashSet<string> _numberConstructorAliases = new(StringComparer.Ordinal)
    {
        "Number"
    };
    private readonly HashSet<string> _numberPrototypeAliases = new(StringComparer.Ordinal);
    private readonly HashSet<string> _stringConstructorAliases = new(StringComparer.Ordinal)
    {
        "String"
    };
    private readonly HashSet<string> _stringPrototypeAliases = new(StringComparer.Ordinal);
    private readonly HashSet<string> _arrayConstructorAliases = new(StringComparer.Ordinal) { "Array" };
    private readonly HashSet<string> _iteratorSymbolAliases = new(StringComparer.Ordinal);
    private readonly HashSet<string> _mathAliases = new(StringComparer.Ordinal)
    {
        "Math"
    };
    private readonly HashSet<string> _dateConstructorAliases = new(StringComparer.Ordinal)
    {
        "Date"
    };
    private readonly HashSet<string> _datePrototypeAliases = new(StringComparer.Ordinal);
    private readonly HashSet<string> _dateInstanceAliases = new(StringComparer.Ordinal);
    private readonly HashSet<string> _regExpConstructorAliases = new(StringComparer.Ordinal)
    {
        "RegExp"
    };
    private readonly HashSet<string> _regExpPrototypeAliases = new(StringComparer.Ordinal);
    private readonly HashSet<string> _globalObjectAliases = new(StringComparer.Ordinal)
    {
        "globalThis",
        "global"
    };
    private readonly HashSet<(string Fingerprint, int Index)> _invalidCompactRecordSelfFields = [];
    private readonly Dictionary<string, JsonSerializationShape.Record> _canonicalCompactRecordShapes = [];
    private TypeMap? _typeMap;
    private int _constructorReceiverReads;
    private bool _hasPossibleGlobalObjectSource;
    private bool _readsBufferBacking;
    private bool _hasComputedIntlCandidate;
    private bool _hasOpaqueMemberRead;
    private bool _hasEscapedDescriptorOwner;

    public RuntimeFeatureDetector() : this(nativeClassBodiesOnly: false) { }

    internal RuntimeFeatureDetector(bool nativeClassBodiesOnly)
    {
        _nativeClassBodiesOnly = nativeClassBodiesOnly;
        // Start with everything off; the walk flips flags on as triggers are seen.
        _set = new RuntimeFeatureSet
        {
            UsesNewTarget = false,
            UsesArrayBinding = false,
            UsesWithEnvironment = false,
            UsesNet = false,
            UsesHttp = false,
            UsesTls = false,
            UsesDgram = false,
            UsesDns = false,
            UsesFetch = false,
            UsesFs = false,
            UsesCrypto = false,
            UsesZlib = false,
            UsesNodeStreams = false,
            UsesWebStreams = false,
            UsesCluster = false,
            UsesBroadcastChannel = false,
            UsesStructuredClone = false,
            UsesAsyncLocalStorage = false,
            UsesReadline = false,
            UsesTextEncoding = false,
            UsesFinalizationRegistry = false,
            UsesReflectMetadata = false,
            UsesCjsRequire = false,
            UsesJSON = false,
            UsesCompactObjectRecords = false,
            UsesIntl = false,
            UsesConsoleObject = false,
            UsesReflect = false,
            UsesIteratorHelpers = false,
            UsesIteratorConstructorMutation = false,
            UsesPromise = false,
            UsesArrayFromAsync = false,
            UsesArguments = false,
            UsesExternalFieldReads = false,
            UsesUserClasses = false,
            UsesObjectDefinitionRuntime = false,
            UsesPropertyWrites = false,
            UsesOpaqueMemberWrites = false,
            UsesDate = false,
            UsesRegExp = false,
            UsesBuffer = false,
            UsesDomException = false,
            UsesBigInt = false,
            UsesOs = false,
            UsesChildProcess = false,
            UsesVm = false,
            UsesSourceExecution = false,
            UsesTty = false,
            UsesPerf = false,
            UsesAbortController = false,
            UsesAbortSignalAny = false,
            UsesProxy = false,
            UsesDynamicImport = false,
            UsesModuleNamespaces = false,
            UsesAsyncGenerator = false,
            UsesYieldStar = false,
            UsesForAwaitOf = false,
            UsesWeakRef = false,
            UsesWeakMap = false,
            UsesWeakSet = false,
            UsesMap = false,
            UsesSet = false,
            UsesDynamicPropertyDescriptors = false,
            DeletedPropertyNames = new(StringComparer.Ordinal),
            UsesObjectIntegrityMutation = false,
            UsesClassPrototypeMutation = false,
            UsesDatePrototypeMutation = false,
            UsesDateConstructorMutation = false,
            UsesTimerFunctionValues = false,
            UsesMicrotaskFunctionValues = false,
            UsesPromisePrototypeMutation = false,
            UsesArrayPrototypeMutation = false,
            UsesArrayMethodValues = false,
            UsesArrayReceiverScopes = false,
            UsesInlineArrayPrototypeScopes = false,
            UsesNumberPrototypeMutation = false,
            UsesStringPrototypeMutation = false,
            UsesMathMutation = false,
            UsesNumberConstructorMutation = false,
            UsesRegExpPrototypeMutation = false,
            UsesGlobalParseIntMutation = false,
            PotentiallyMaterializesUnknownCompactObjectRecordShape = false,
            TypedArrays = RuntimeFeatureSet.TypedArrayKinds.None,
        };
    }

    public RuntimeFeatureSet Detect(List<Stmt> statements, TypeMap? typeMap = null)
    {
        _typeMap = typeMap;
        _set.UsesAliasedGlobalEvaluator = _nativeClassBodiesOnly &&
            GlobalEvaluatorProvenanceAnalysis.RequiresRuntime(statements, typeMap);
        CollectStableSourceFunctionNames(statements);
        CollectCanonicalCompactRecordShapes(statements);
        foreach (var stmt in statements)
            VisitStmt(stmt);
        // An unknown key might replace push. If these resets are the only
        // risk, the emitted index setters can guard Promise appends at runtime.
        // All other consumers still see a possible prototype mutation.
        if (_hasComputedPromiseReset)
        {
            _set.GuardPromiseArrayPush = !_set.UsesArrayPrototypeMutation && !_set.MayRedefineClassFields &&
                !_set.AssignedMemberNames.Contains("push");
            _set.UsesArrayPrototypeMutation = true;
        }
        // An unknown indexed read alone (e.g. a dictionary lookup) says
        // nothing about writes. Combine the two facts after visiting all
        // statements so it does not matter in which order aliases appear.
        if (_hasOpaqueMemberRead)
        {
            if (_hasEscapedDescriptorOwner) _set.UsesComputedClassMemberWrites = true;
            if (_set.UsesComputedClassMemberWrites) _set.UsesClassPrototypeMutation = true;
        }
        if (!_set.UsesIntl && _hasPossibleGlobalObjectSource && _hasComputedIntlCandidate)
        {
            // Resolve global receivers and captured aliases using binding identities.
            _set.UsesIntl = GlobalEvaluatorProvenanceAnalysis.ReadsGlobalProperty(
                statements, typeMap, "Intl", computedOnly: true);
        }
        ExpandStructuralMaterializationShapes();
        StableCompactRecordLocalAnalyzer.Analyze(statements, typeMap, _set);
        LocalRecordArrayAnalyzer.Analyze(statements, typeMap, _set);

        // The emitter selects the discarded one-element push intrinsic only
        // while both of these whole-program guards remain clear. Keep literal
        // eligibility synchronized with that exact boundary even when the
        // observable mutation appears later in source order.
        if (_set.UsesDynamicPropertyDescriptors || _set.UsesArrayPrototypeMutation)
        {
            _set.CompactObjectRecordStablePushLiterals.Clear();
            _set.CompactObjectRecordStablePushShapes.Clear();
        }

        // Implications between feature flags (one feature pulls in another's
        // emit machinery). Applied after the walk so flags-set-by-trigger
        // can cascade once.
        if (_set.UsesFetch)
        {
            // fetch(), Headers, Request, Response all emit through the HTTP
            // module's EmitHttpModuleMethods + EmitHeadersClass.
            _set.UsesHttp = true;
        }
        if (_set.UsesHttp)
        {
            // $HttpServer extends $NetServer, so HTTP types must come with net.
            _set.UsesNet = true;
            // $Runtime's HTTP module methods call JsonParse/JsonStringify for
            // request/response body handling.
            _set.UsesJSON = true;
        }
        if (_set.UsesTls)
        {
            // $TlsSocket etc. extend $NetSocket-ish plumbing.
            _set.UsesNet = true;
        }
        if (_set.UsesFs || _set.UsesHttp || _set.UsesZlib)
        {
            // $FsReadStream / $FsWriteStream extend $Readable / $Writable.
            // $HttpServer's responder writes to a $Writable (chunked encoding).
            // $TSZlibTransform extends $Transform.
            _set.UsesNodeStreams = true;
        }
        // $Buffer is the return type of crypto's hash.digest, fs.readFileSync,
        // zlib.gzipSync, fetch's response.arrayBuffer, dgram messages, etc.
        // TextEncoder.encode also returns a $Buffer.
        // Imply UsesBuffer from any feature that produces or consumes Buffer.
        if (_set.UsesCrypto || _set.UsesFs || _set.UsesZlib || _set.UsesHttp
            || _set.UsesFetch || _set.UsesDgram || _set.UsesNet
            || _set.UsesTextEncoding)
        {
            _set.UsesBuffer = true;
        }
        // Base64 errors and dynamic access to the global object can expose
        // DOMException without a direct reference to its constructor.
        _set.UsesDomException |= _set.UsesBuffer || _hasPossibleGlobalObjectSource
            || _set.UsesSourceExecution || _set.UsesVm;
        // WebCrypto (#1063): subtle results are $ArrayBuffer and getRandomValues
        // consumes $TypedArray views. Reading a Buffer backing store also exposes ArrayBuffer.
        if (_set.UsesCrypto || (_set.UsesBuffer && (_readsBufferBacking || _set.UsesReflect)))
        {
            _set.TypedArrays |= RuntimeFeatureSet.TypedArrayKinds.ArrayBuffer
                              | RuntimeFeatureSet.TypedArrayKinds.TypedArrayBase;
        }
        // Anything that needs a typed-array kind also needs $TypedArray + $ArrayBuffer.
        if (_set.TypedArrays != RuntimeFeatureSet.TypedArrayKinds.None)
        {
            _set.TypedArrays |= RuntimeFeatureSet.TypedArrayKinds.ArrayBuffer
                              | RuntimeFeatureSet.TypedArrayKinds.TypedArrayBase;
        }
        // BigInt64Array / BigUint64Array store BigInteger values, and DataView
        // exposes get/setBigInt64 plus get/setBigUint64. Even without a `123n`
        // literal in the source, those surfaces require strict ToBigInt and
        // the BigInt helpers. Imply UsesBigInt to keep them emitted.
        if ((_set.TypedArrays & (RuntimeFeatureSet.TypedArrayKinds.BigInt64
                              | RuntimeFeatureSet.TypedArrayKinds.BigUint64
                              | RuntimeFeatureSet.TypedArrayKinds.DataView)) != 0)
        {
            _set.UsesBigInt = true;
        }
        // ReadableStream's pipeTo / pipeThrough check signal abort state, and
        // fetch's request handler honours AbortSignal cancellation. Imply
        // UsesAbortController so AbortSignalGetAborted/GetReason exist.
        if (_set.UsesWebStreams || _set.UsesFetch || _set.UsesHttp)
        {
            _set.UsesAbortController = true;
        }
        // AbortSignal.any is emitted as part of the AbortController method cluster
        // and registered on the AbortSignal namespace singleton, so it needs the
        // base AbortController machinery present.
        if (_set.UsesAbortSignalAny)
        {
            _set.UsesAbortController = true;
        }
        // Promise is a shared dependency of async syntax and of emitted module
        // families that expose Promise-returning APIs. Keep these implications
        // coarse and conservative: over-emission is preferable to leaving a
        // metadata reference to an omitted $Promise helper. A possible prototype
        // mutation alone does not produce a Promise: ordinary Object/Reflect
        // operations must not add unrelated Task producers to a native guest.
        if (_set.UsesArrayFromAsync)
        {
            // A user-provided constructor needs CreateDataProperty and strict Set.
            _set.UsesObjectDefinitionRuntime = true;
            _set.UsesPropertyWrites = true;
            _set.UsesPromise = true;
        }
        if (_set.UsesDynamicImport ||
            _set.UsesAsyncGenerator || _set.UsesForAwaitOf || _set.UsesFetch ||
            _set.UsesHttp || _set.UsesDns || _set.UsesFs || _set.UsesCrypto ||
            _set.UsesNodeStreams || _set.UsesWebStreams || _set.UsesReadline ||
            _set.UsesChildProcess || _set.UsesVm || _set.UsesSourceExecution)
        {
            _set.UsesPromise = true;
        }
        if (_set.UsesDynamicImport || _set.UsesSourceExecution || _set.UsesVm ||
            _set.UsesCjsRequire)
        {
            _set.PotentiallyMaterializesUnknownCompactObjectRecordShape = true;
        }

        if (_set.UsesSourceExecution || _set.UsesVm)
        {
            _set.UsesStructuredClone = true;
            _set.UsesExternalFieldReads = true;
        }

        return _set;
    }

    // ── Module-name → feature mapping ─────────────────────────────────────

    private void HandleModulePath(string path, Stmt.Import? import = null)
    {
        // Strip "node:" prefix that Node.js permits on builtins.
        var p = path.StartsWith("node:") ? path[5..] : path;
        if (p is "dns/promises" or "primitive:dns/promises" or "fs/promises" or "primitive:fs/promises" or
            "crypto/promises" or "stream/promises" or "stream/consumers" or
            "primitive:stream/consumers" or "readline/promises" or
            "timers/promises" or "primitive:timers/promises")
        {
            _set.UsesPromise = true;
        }
        switch (p)
        {
            case "net":
            case "primitive:net":
                _set.UsesNet = true; break;
            case "http":
            case "https":
                _set.UsesHttp = true; _set.UsesNet = true; break;  // http server inherits net
            case "tls":
                _set.UsesTls = true; _set.UsesNet = true; break;
            case "dgram":
                _set.UsesDgram = true; break;
            case "dns":
            case "dns/promises":
            case "primitive:dns":
            case "primitive:dns/promises":
                _set.UsesDns = true; break;
            case "fs":
            case "fs/promises":
            case "primitive:fs/promises":
                _set.UsesFs = true; break;
            case "crypto":
            case "crypto/promises":
                _set.UsesCrypto = true; break;
            case "zlib":
            // The stdlib/node/zlib.ts facade's own primitive import — detected when
            // the bundled facade AST is scanned, so zlib IL helpers are emitted even
            // if the user-facing 'zlib' specifier escaped detection (e.g. dynamic require).
            case "primitive:zlib":
                _set.UsesZlib = true; break;
            case "buffer":
                // `import { atob, isUtf8, ... } from 'buffer'` may not reference the
                // Buffer class directly; ensure $Buffer + the module helpers are emitted.
                _set.UsesBuffer = true; break;
            case "os":
                _set.UsesOs = true; break;
            case "child_process":
                // spawn()/fork() expose stdout/stderr as $Readable and stdin as
                // $Writable; exec/execFile with encoding:'buffer' produce a $Buffer.
                _set.UsesChildProcess = true;
                _set.UsesNodeStreams = true;
                _set.UsesBuffer = true;
                break;
            case "vm":
                _set.UsesVm = true; break;
            case "sharpts:execution":
                _set.UsesSourceExecution = true; break;
            case "tty":
                _set.UsesTty = true; break;
            case "perf_hooks":
                _set.UsesPerf = true; break;
            case "stream":
            case "stream/promises":
            case "stream/web":
                _set.UsesNodeStreams = true;
                if (p == "stream/web") _set.UsesWebStreams = true;
                break;
            case "stream/consumers":
            case "primitive:stream/consumers":
                _set.UsesNodeStreams = true;
                _set.UsesWebStreams = true;
                _set.UsesBuffer = true;
                _set.UsesPromise = true;
                _set.TypedArrays |= RuntimeFeatureSet.TypedArrayKinds.ArrayBuffer;
                break;
            case "cluster":
                _set.UsesCluster = true; break;
            case "readline":
            case "readline/promises":
                _set.UsesReadline = true; break;
            // `import 'util'` needs no runtime feature flags: the util module is
            // pure stdlib TS compiled with the program (only console.dir's
            // inspect helpers remain emitted, and those are unconditional).
            case "worker_threads":
                _set.UsesBroadcastChannel = true;
                _set.UsesAsyncLocalStorage = true;
                // Worker.terminate() returns a native Promise. A worker script
                // importing only parentPort/isMainThread needs no Promise runtime.
                if (import is null || import.DefaultImport is not null || import.NamespaceImport is not null
                    || import.NamedImports?.Any(i => !i.IsTypeOnly && i.Imported.Lexeme == "Worker") == true)
                    _set.UsesPromise = true;
                break;
            case "async_hooks":
                _set.UsesAsyncLocalStorage = true; break;
            case "timers/promises":
            case "primitive:timers/promises":
                _set.UsesPromise = true; break;
        }
    }

    // ── Bare-identifier triggers ──────────────────────────────────────────

    private void HandleIdentifier(string name)
    {
        switch (name)
        {
            case "arguments":
                _set.UsesArguments = true;
                break;
            case "structuredClone":
                _set.UsesStructuredClone = true;
                break;
            case "queueMicrotask":
                _set.UsesMicrotaskFunctionValues = true;
                break;
            case "setTimeout":
            case "clearTimeout":
            case "setInterval":
            case "clearInterval":
            case "setImmediate":
            case "clearImmediate":
                _set.UsesTimerFunctionValues = true;
                break;
            // A value-form reference can alias the integrity mutators
            // (`const O = Object; O.freeze(value)`). Conservatively disable
            // the direct class-setter shortcut for any opaque Object access
            // or dynamic source execution.
            case "Object":
            case "eval":
            case "Function":
                _set.UsesObjectDefinitionRuntime = true;
                _set.UsesObjectIntegrityMutation = true;
                if (name is "eval" or "Function")
                {
                    _set.UsesDomException = true;
                    // Callable discovery can expose helper calls from grouped,
                    // indirect or aliased literal source after this feature walk.
                    _set.UsesArrayBinding = true;
                    _set.UsesWithEnvironment = true;
                    _set.UsesArguments = true;
                    _set.UsesExternalFieldReads = true;
                    _set.UsesTimerFunctionValues = true;
                    _set.UsesMicrotaskFunctionValues = true;
                    _set.UsesArrayMethodValues = true;
                    // Callable discovery can parse indirect/grouped literal
                    // eval after this walk. Retain receiver scopes for opaque
                    // source as well as the direct eval AST visited below.
                    _set.UsesArrayReceiverScopes = true;
                    if (name == "eval")
                        _set.UsesInlineArrayPrototypeScopes = true;
                    _set.UsesDatePrototypeMutation = true;
                    _set.UsesDateConstructorMutation = true;
                    _set.UsesRegExpPrototypeMutation = true;
                    _set.UsesStringPrototypeMutation = true;
                    _set.UsesMathMutation = true;
                }
                break;

            // Fetch family
            case "fetch":
            case "Headers":
            case "Request":
            case "Response":
                _set.UsesFetch = true; break;

            // WebCrypto global (#1063): bare `crypto` / `globalThis.crypto` without
            // an import still needs $WebCrypto + the crypto helpers emitted. A local
            // variable named crypto over-emits harmlessly.
            case "crypto":
                _set.UsesCrypto = true; break;

            // Worker/channel values can reach the clone graph without naming the global clone.
            case "MessageChannel":
            case "MessagePort":
            case "Worker":
                _set.UsesStructuredClone = true; break;
            case "BroadcastChannel":
                _set.UsesBroadcastChannel = true; break;
            case "AsyncLocalStorage":
                _set.UsesAsyncLocalStorage = true; break;

            // Encoding
            case "TextEncoder":
            case "TextDecoder":
                _set.UsesTextEncoding = true; break;

            // GC observers
            case "FinalizationRegistry":
                _set.UsesFinalizationRegistry = true; break;

            // Web Streams (also detected via `new` below; bare identifier covers
            // patterns like `globalThis.ReadableStream`).
            case "ReadableStream":
            case "WritableStream":
            case "TransformStream":
                _set.UsesWebStreams = true; break;

            // Atomics — operates on typed arrays. Pull in $TypedArray + $ArrayBuffer +
            // $SharedArrayBuffer so the Atomics helpers (gated on HasAnyTypedArray) get
            // emitted along with their dependencies.
            case "Atomics":
                _set.TypedArrays |= RuntimeFeatureSet.TypedArrayKinds.ArrayBuffer
                                  | RuntimeFeatureSet.TypedArrayKinds.SharedArrayBuffer
                                  | RuntimeFeatureSet.TypedArrayKinds.TypedArrayBase;
                break;

            // Typed arrays — bare identifier and `new X(...)` paths land here.
            case "ArrayBuffer":
                _set.TypedArrays |= RuntimeFeatureSet.TypedArrayKinds.ArrayBuffer; break;
            case "SharedArrayBuffer":
                _set.TypedArrays |= RuntimeFeatureSet.TypedArrayKinds.SharedArrayBuffer; break;
            case "DataView":
                _set.TypedArrays |= RuntimeFeatureSet.TypedArrayKinds.DataView
                                  | RuntimeFeatureSet.TypedArrayKinds.ArrayBuffer;
                break;
            case "Int8Array":
                _set.TypedArrays |= RuntimeFeatureSet.TypedArrayKinds.Int8
                                  | RuntimeFeatureSet.TypedArrayKinds.ArrayBuffer
                                  | RuntimeFeatureSet.TypedArrayKinds.TypedArrayBase;
                break;
            case "Uint8Array":
                _set.TypedArrays |= RuntimeFeatureSet.TypedArrayKinds.Uint8
                                  | RuntimeFeatureSet.TypedArrayKinds.ArrayBuffer
                                  | RuntimeFeatureSet.TypedArrayKinds.TypedArrayBase;
                break;
            case "Uint8ClampedArray":
                _set.TypedArrays |= RuntimeFeatureSet.TypedArrayKinds.Uint8Clamped
                                  | RuntimeFeatureSet.TypedArrayKinds.ArrayBuffer
                                  | RuntimeFeatureSet.TypedArrayKinds.TypedArrayBase;
                break;
            case "Int16Array":
                _set.TypedArrays |= RuntimeFeatureSet.TypedArrayKinds.Int16
                                  | RuntimeFeatureSet.TypedArrayKinds.ArrayBuffer
                                  | RuntimeFeatureSet.TypedArrayKinds.TypedArrayBase;
                break;
            case "Uint16Array":
                _set.TypedArrays |= RuntimeFeatureSet.TypedArrayKinds.Uint16
                                  | RuntimeFeatureSet.TypedArrayKinds.ArrayBuffer
                                  | RuntimeFeatureSet.TypedArrayKinds.TypedArrayBase;
                break;
            case "Int32Array":
                _set.TypedArrays |= RuntimeFeatureSet.TypedArrayKinds.Int32
                                  | RuntimeFeatureSet.TypedArrayKinds.ArrayBuffer
                                  | RuntimeFeatureSet.TypedArrayKinds.TypedArrayBase;
                break;
            case "Uint32Array":
                _set.TypedArrays |= RuntimeFeatureSet.TypedArrayKinds.Uint32
                                  | RuntimeFeatureSet.TypedArrayKinds.ArrayBuffer
                                  | RuntimeFeatureSet.TypedArrayKinds.TypedArrayBase;
                break;
            case "Float32Array":
                _set.TypedArrays |= RuntimeFeatureSet.TypedArrayKinds.Float32
                                  | RuntimeFeatureSet.TypedArrayKinds.ArrayBuffer
                                  | RuntimeFeatureSet.TypedArrayKinds.TypedArrayBase;
                break;
            case "Float64Array":
                _set.TypedArrays |= RuntimeFeatureSet.TypedArrayKinds.Float64
                                  | RuntimeFeatureSet.TypedArrayKinds.ArrayBuffer
                                  | RuntimeFeatureSet.TypedArrayKinds.TypedArrayBase;
                break;
            case "BigInt64Array":
                _set.TypedArrays |= RuntimeFeatureSet.TypedArrayKinds.BigInt64
                                  | RuntimeFeatureSet.TypedArrayKinds.ArrayBuffer
                                  | RuntimeFeatureSet.TypedArrayKinds.TypedArrayBase;
                break;
            case "BigUint64Array":
                _set.TypedArrays |= RuntimeFeatureSet.TypedArrayKinds.BigUint64
                                  | RuntimeFeatureSet.TypedArrayKinds.ArrayBuffer
                                  | RuntimeFeatureSet.TypedArrayKinds.TypedArrayBase;
                break;

            // CJS plumbing
            case "require":
            case "module":
            case "exports":
                _set.UsesCjsRequire = true; break;

            // Bare JSON identifier — covers `globalThis.JSON`, `const j = JSON`,
            // and the more common `JSON.parse(...)` (which also passes through
            // HandleMemberAccess). Conservative — flag on any reference.
            case "console":
                _set.UsesConsoleObject = true; break;
            case "JSON":
                _set.UsesJSON = true; break;

            // Bare Intl namespace references, including qualified constructors.
            case "Intl":
                _set.UsesIntl = true; break;

            // Reflect — used both for ES2015 Reflect.get/set/has/etc. and for
            // Reflect.metadata (which has its own UsesReflectMetadata flag).
            // We flag Reflect generally; the metadata-specific arms are still
            // flagged separately via HandleMemberAccess for finer granularity.
            case "Reflect":
                _set.UsesObjectDefinitionRuntime = true;
                _set.UsesObjectIntegrityMutation = true;
                _set.UsesReflect = true; break;

            // Date — bare identifier covers `new Date()`, `Date.now()`,
            // `Date.parse(...)`, value-form `globalThis.Date`, etc.
            case "Date":
                _set.UsesDate = true; break;

            // Promise — direct static calls, construction, subclassing, and
            // value-form aliases all need the complete emitted Promise family.
            case "Promise":
                _set.UsesPromise = true; break;

            // RegExp — bare identifier covers `new RegExp(...)` and
            // `RegExp.X` constructors. Regex literals (/pattern/) get a
            // separate trigger via VisitExpr's RegexLiteral case.
            case "RegExp":
                _set.UsesRegExp = true; break;

            // Node stream class names — both bare references and `new X()` end
            // up here. Conservative — flag if mentioned, even when shadowed.
            case "Readable":
            case "Writable":
            case "Duplex":
            case "Transform":
            case "PassThrough":
                _set.UsesNodeStreams = true; break;

            // Node Buffer — covers `Buffer.from(...)`, `Buffer.alloc(...)`,
            // `new Buffer(...)` (deprecated but still supported), and bare
            // value-form access.
            case "Buffer":
            // Global atob/btoa share the emitted Base64 helpers with node:buffer.
            case "atob":
            case "btoa":
                _set.UsesBuffer = true; break;
            case "DOMException":
                _set.UsesDomException = true; break;

            // BigInt — `BigInt(123)` constructor calls, `BigInt.asIntN(...)`,
            // and bare value-form access. The `123n` literal path is detected
            // separately via Expr.Literal in VisitExpr (BigInteger value).
            case "BigInt":
                _set.UsesBigInt = true; break;

            // Performance — `performance.now()`, `performance.timeOrigin`. The
            // perf_hooks module path also flips UsesPerf via HandleModulePath.
            case "performance":
                _set.UsesPerf = true; break;

            // AbortController / AbortSignal — `new AbortController()`,
            // bare value-form access, also implicitly used by fetch/timer cancel.
            case "AbortController":
            case "AbortSignal":
                _set.UsesAbortController = true; break;

            // Proxy — `new Proxy(target, handler)` or bare value-form access.
            case "Proxy":
                _set.UsesProxy = true; break;

            // Weak collections — `new WeakRef(t)`, `new WeakMap()`, `new WeakSet()`.
            // Each has an isolated emitter; methods are not consumed by other
            // emit paths, so the gate is safe.
            case "WeakRef":
                _set.UsesWeakRef = true; break;
            case "WeakMap":
                _set.UsesWeakMap = true; break;
            case "WeakSet":
                _set.UsesWeakSet = true; break;

            case "Iterator":
                _set.UsesIteratorHelpers = true;
                if (_constructorReceiverReads == 0)
                    _set.UsesIteratorConstructorMutation = true;
                break;

            // Map / Set collections — bare or `new`. Their dispatch is
            // cross-cutting: GetFieldsProperty and InvokeMethodValue route
            // Dictionary<object,object> / HashSet<object> receivers through
            // GetMapProperty/GetSetProperty. The dispatch arms fold up under
            // the same flag (see RuntimeEmitter.Objects.Properties).
            case "Map":
                _set.UsesMap = true; break;
            case "Set":
                _set.UsesSet = true; break;

            // globalThis / global escape hatch — many runtime identifiers can be
            // resolved through these. Set the broad-net features as a safety
            // valve; the fine-grained ones still get set by their own triggers.
            case "globalThis":
            case "global":
                _set.UsesIteratorHelpers = true;
                _set.UsesIteratorConstructorMutation = true;
                _set.UsesArrayFromAsync = true;
                _hasPossibleGlobalObjectSource = true;
                _set.UsesConsoleObject = true;
                _set.UsesStructuredClone = true;
                _set.UsesTimerFunctionValues = true;
                _set.UsesMicrotaskFunctionValues = true;
                _set.UsesDateConstructorMutation = true;
                _set.UsesObjectDefinitionRuntime = true;
                _set.UsesArrayReceiverScopes = true;
                _set.UsesObjectIntegrityMutation = true;
                _set.UsesPromise = true;
                _set.UsesRegExpPrototypeMutation = true;
                _set.UsesFetch = true;
                _set.UsesTextEncoding = true;
                _set.UsesWebStreams = true;
                _set.UsesBroadcastChannel = true;
                _set.UsesFinalizationRegistry = true;
                _set.UsesMap = true;
                _set.UsesWeakMap = true;
                _set.UsesWeakSet = true;
                _set.UsesJSON = true;
                _set.UsesReflect = true;
                _set.TypedArrays = RuntimeFeatureSet.TypedArrayKinds.All;
                break;
        }
    }

    // ── Member-access triggers ───────────────────────────────────────────

    private void HandleMemberAccess(string objectName, string memberName)
    {
        if (objectName == "Reflect")
        {
            if (memberName == "metadata" || memberName == "defineMetadata" || memberName == "getMetadata")
                _set.UsesReflectMetadata = true;
            // Any other Reflect.X access flips the broader flag (Reflect.set/get/etc.)
            _set.UsesReflect = true;
        }
        // process.stdout / process.stderr / process.stdin are $Writable / $Readable
        // singletons that only exist when Node streams are emitted.
        if (objectName == "process" && (memberName == "stdout" || memberName == "stderr" || memberName == "stdin"))
        {
            _set.UsesNodeStreams = true;
        }
        // JSON.parse / JSON.stringify — accept both lowercase / capitalized forms
        // and uppercase identifier `JSON` (the standard one). Conservative: any
        // member access on `JSON` flips the flag.
        if (objectName == "JSON")
        {
            _set.UsesJSON = true;
        }
        // `os` namespace (`import * as os`) member access — `os.platform()`,
        // `os.cpus()`, etc. The module-path trigger covers the import; this
        // catches the rare case where `os` is bound by other means
        // (e.g. `globalThis.os` or a local with the same name and any-typed).
        if (objectName == "os")
        {
            _set.UsesOs = true;
        }
        // `.isTTY` access on any receiver — typically `process.stdout.isTTY`.
        // Conservative; false positives just over-emit a tiny isatty helper.
        if (memberName == "isTTY")
        {
            _set.UsesTty = true;
        }
        // `AbortSignal.any([...])` late-binds to RuntimeTypes.AbortSignalAnyCompiled via
        // reflection on its normal path, so a program that actually calls it needs SharpTS.dll
        // co-located at runtime. This precise flag drives Deployment.Require("AbortSignal.any")
        // without penalising the common, pure-IL AbortController + fetch case (#116).
        if (objectName == "AbortSignal" && memberName == "any")
        {
            _set.UsesAbortSignalAny = true;
        }
    }

    // ── Statement walk ────────────────────────────────────────────────────

    private void VisitStmt(Stmt? stmt)
    {
        if (stmt is null) return;
        switch (stmt)
        {
            case Stmt.Import imp:
                if (!imp.IsTypeOnly && (Modules.DotNetImports.IsDotNetSpecifier(imp.ModulePath) ||
                    Modules.DotNetExtensionImports.IsSpecifier(imp.ModulePath)))
                    _set.UsesExternalFieldReads = true;
                if (!imp.IsTypeOnly && imp.NamespaceImport is not null &&
                    Runtime.BuiltIns.Modules.BuiltInModuleRegistry.GetModuleName(imp.ModulePath) is null &&
                    !Modules.DotNetImports.IsDotNetSpecifier(imp.ModulePath) && !Modules.DotNetExtensionImports.IsSpecifier(imp.ModulePath))
                    _set.UsesModuleNamespaces = true;
                HandleModulePath(imp.ModulePath, imp);
                break;
            case Stmt.ImportRequire req:
                HandleModulePath(req.ModulePath);
                _set.UsesCjsRequire = true;
                break;
            case Stmt.Export exp:
                _set.UsesArrayMethodValues = true;
                // Hosted consumers may inspect callback/search function values
                // on exported arrays even when this producer never names them.
                _set.UsesArrayReceiverScopes = true;
                if (exp.Declaration is Stmt.Function exportedFunction && _typeMap is not null)
                {
                    var functionType = _typeMap.GetFunctionType(exportedFunction.Name.Lexeme);
                    if (functionType is not null)
                    {
                        MarkPotentiallyMaterialized(functionType.ReturnType);
                        foreach (var parameterType in functionType.ParamTypes)
                            MarkPotentiallyMaterialized(parameterType);
                    }
                }
                else if (exp.Declaration is Stmt.Var exportedVar && exportedVar.Initializer is not null)
                {
                    MarkPotentiallyMaterialized(exportedVar.Initializer);
                }
                else if (exp.Declaration is Stmt.Const exportedConst)
                {
                    MarkPotentiallyMaterialized(exportedConst.Initializer);
                }
                if (exp.Declaration is not null) VisitStmt(exp.Declaration);
                if (exp.DefaultExpr is not null)
                {
                    MarkPotentiallyMaterialized(exp.DefaultExpr);
                    VisitExpr(exp.DefaultExpr);
                }
                if (exp.ExportAssignment is not null)
                {
                    MarkPotentiallyMaterialized(exp.ExportAssignment);
                    VisitExpr(exp.ExportAssignment);
                }
                break;

            case Stmt.Block block:
                VisitStatementList(block.Statements);
                break;

            case Stmt.Expression es:
                MarkStableDiscardedArrayPushLiteral(es.Expr);
                VisitExpr(es.Expr);
                break;

            case Stmt.Var var:
                if (var.DestructuringSource != DestructuringSourceKind.None)
                    _set.UsesObjectDefinitionRuntime = true;
                if (var.Initializer is not null)
                {
                    if (IsPossibleEval(var.Initializer)) _evalAliases.Add(var.Name.Lexeme);
                    TrackGlobalObjectAlias(var.Name.Lexeme, var.Initializer);
                    TrackNumberAlias(var.Name.Lexeme, var.Initializer);
                    TrackStringAlias(var.Name.Lexeme, var.Initializer);
                    TrackArrayAliases(var.Name.Lexeme, var.Initializer);
                    TrackMathAlias(var.Name.Lexeme, var.Initializer);
                    TrackDateAlias(var.Name.Lexeme, var.Initializer);
                    TrackRegExpAlias(var.Name.Lexeme, var.Initializer);
                    if (_opaqueValueBindings.Contains(var.Name.Lexeme) || IsOpaqueCheckedBinding(var.Name))
                        MarkPotentiallyMaterialized(var.Initializer);
                    VisitExpr(var.Initializer);
                }
                break;

            case Stmt.Const cst:
                if (_typeMap?.GetValueBinding(cst.Name) is { } arrayBinding && IsArrayView(_typeMap.Get(cst.Initializer)))
                    _constantArrayViews.Add(arrayBinding);
                if (IsPossibleEval(cst.Initializer)) _evalAliases.Add(cst.Name.Lexeme);
                TrackGlobalObjectAlias(cst.Name.Lexeme, cst.Initializer);
                TrackNumberAlias(cst.Name.Lexeme, cst.Initializer);
                TrackStringAlias(cst.Name.Lexeme, cst.Initializer);
                TrackArrayAliases(cst.Name.Lexeme, cst.Initializer);
                TrackMathAlias(cst.Name.Lexeme, cst.Initializer);
                TrackDateAlias(cst.Name.Lexeme, cst.Initializer);
                TrackRegExpAlias(cst.Name.Lexeme, cst.Initializer);
                if (_opaqueValueBindings.Contains(cst.Name.Lexeme) || IsOpaqueCheckedBinding(cst.Name))
                    MarkPotentiallyMaterialized(cst.Initializer);
                VisitExpr(cst.Initializer);
                break;

            case Stmt.AutoAccessor aa:
                if (aa.Initializer is not null) VisitExpr(aa.Initializer);
                break;

            case Stmt.StaticBlock sb:
                foreach (var s in sb.Body) VisitStmt(s);
                break;

            case Stmt.Sequence seq:
                foreach (var s in seq.Statements) VisitStmt(s);
                break;

            case Stmt.Using usg:
                if (usg.IsAsync)
                    _set.UsesPromise = true;
                foreach (var binding in usg.Bindings)
                {
                    if (binding.DestructuringPattern is not null)
                    {
                        _set.UsesObjectDefinitionRuntime = true;
                        VisitExpr(binding.DestructuringPattern);
                    }
                    VisitExpr(binding.Initializer);
                }
                break;

            case Stmt.Function fn:
                if (fn.IsAsync)
                {
                    _set.UsesPromise = true;
                    if (fn.IsGenerator)
                        _set.UsesAsyncGenerator = true;
                }
                foreach (var p in fn.Parameters)
                    if (p.DefaultValue is not null) VisitExpr(p.DefaultValue);
                if (fn.Body is not null)
                {
                    TrackPlainParameters(fn.Parameters);
                    VisitStatementList(fn.Body);
                }
                break;

            case Stmt.Class cls:
                if (cls.Decorators?.Any(decorator => decorator.Expression is Expr.Call
                    { Callee: Expr.Variable { Name.Lexeme: "DotNetType" } }) == true)
                    _set.UsesExternalFieldReads = true;
                // Native output need not retain source-class machinery for a
                // declaration that the class producer never emits. This is
                // reachability selection, not a runtime owner certificate.
                if (!_nativeClassBodiesOnly || ILCompiler.EmitsSourceClassBody(cls))
                    _set.UsesUserClasses = true;
                if (cls.Methods.Any(method => !method.IsStatic && method.ComputedKey is { } key && IsSymbolIterator(key)))
                    _set.UsesArrayPrototypeMutation = true;
                foreach (var expression in ClassDefinitionExpressions.Enumerate(cls))
                    VisitExpr(expression);
                foreach (var m in cls.Methods)
                {
                    // Class methods can be `async *foo()` — async generators.
                    // The Stmt.Function visit happens via ClassMembersBuild,
                    // not the top-level Stmt switch, so re-check the flags here.
                    if (m.IsAsync)
                    {
                        _set.UsesPromise = true;
                        if (m.IsGenerator)
                            _set.UsesAsyncGenerator = true;
                    }
                    foreach (var p in m.Parameters)
                        if (p.DefaultValue is not null) VisitExpr(p.DefaultValue);
                    if (m.Body is not null)
                        foreach (var s in m.Body) VisitStmt(s);
                }
                foreach (var f in cls.Fields)
                    if (f.Initializer is not null) VisitExpr(f.Initializer);
                if (cls.AutoAccessors is not null)
                    foreach (var accessor in cls.AutoAccessors) VisitStmt(accessor);
                if (cls.Accessors is not null)
                    foreach (var a in cls.Accessors)
                        foreach (var s in a.Body) VisitStmt(s);
                if (cls.StaticInitializers is not null)
                    foreach (var s in cls.StaticInitializers) VisitStmt(s);
                break;

            case Stmt.Field field:
                if (field.Initializer is not null) VisitExpr(field.Initializer);
                break;

            case Stmt.Accessor acc:
                foreach (var s in acc.Body) VisitStmt(s);
                break;

            case Stmt.Namespace ns:
                foreach (var s in ns.Members) VisitStmt(s);
                break;

            case Stmt.If ifs:
                VisitExpr(ifs.Condition);
                VisitStmt(ifs.ThenBranch);
                if (ifs.ElseBranch is not null) VisitStmt(ifs.ElseBranch);
                break;
            case Stmt.While w:
                VisitExpr(w.Condition);
                VisitStmt(w.Body);
                break;
            case Stmt.DoWhile dw:
                VisitStmt(dw.Body);
                VisitExpr(dw.Condition);
                break;
            case Stmt.For f:
                _set.HasCallbackSum |= CallbackSum.Match(f) != null;
                if (f.Initializer is not null) VisitStmt(f.Initializer);
                if (f.Condition is not null) VisitExpr(f.Condition);
                if (f.Increment is not null) VisitExpr(f.Increment);
                VisitStmt(f.Body);
                break;
            case Stmt.ForOf fo:
                if (fo.IsAsync)
                {
                    _set.UsesForAwaitOf = true;
                    _set.UsesPromise = true;
                }
                VisitExpr(fo.Iterable);
                VisitStmt(fo.Body);
                break;
            case Stmt.ForIn fi:
                VisitExpr(fi.Object);
                VisitStmt(fi.Body);
                break;
            case Stmt.Return r:
                if (r.Value is not null) VisitExpr(r.Value);
                break;
            case Stmt.Throw t:
                VisitExpr(t.Value);
                break;
            case Stmt.TryCatch ts:
                foreach (var s in ts.TryBlock) VisitStmt(s);
                if (ts.CatchBlock is not null)
                    foreach (var s in ts.CatchBlock) VisitStmt(s);
                if (ts.FinallyBlock is not null)
                    foreach (var s in ts.FinallyBlock) VisitStmt(s);
                break;
            case Stmt.Switch sw:
                VisitExpr(sw.Subject);
                foreach (var c in sw.Clauses)
                {
                    if (c.Value is { } value) VisitExpr(value);
                    foreach (var s in c.Body) VisitStmt(s);
                }
                break;
            case Stmt.LabeledStatement lab:
                VisitStmt(lab.Statement);
                break;
            case Stmt.Enum { IsAmbient: false, IsConst: false } enumeration:
                foreach (var member in enumeration.Members)
                    VisitExpr(member.Value);
                break;

            // Statements that carry no expressions worth walking.
            default:
                break;
        }
    }

    // ── Expression walk ──────────────────────────────────────────────────

    private static bool UsesArrayReceiverScope(string methodName) => methodName is
        "map" or "filter" or "forEach" or "find" or "findIndex"
        or "findLast" or "findLastIndex" or "some" or "every" or "flatMap"
        or "reduce" or "reduceRight" or "flat" or "includes" or "sort"
        or "toSorted" or "toReversed" or "with" or "at" or "toSpliced"
        or "indexOf" or "lastIndexOf";

    private static bool IsArrayMethodValueName(string name) =>
        UsesArrayReceiverScope(name) || IsArrayMutatorName(name)
        || name is "join" or "pop" or "slice" or "splice" or "concat" or "reverse"
            or "fill" or "copyWithin" or "entries" or "keys" or "values"
            or "toString" or "toLocaleString" or "next";

    private void TrackFieldMutationMember(string name)
    {
        if (name == "deleteProperty") _set.DeletedPropertyNames = null;
        // These functions can be extracted and later called with a class
        // instance (including a structurally typed alias) as their target.
        if (name is "assign" or "defineProperty" or "defineProperties")
            _set.UsesComputedClassMemberWrites = true;
        // A constructor alias can reach Object.defineProperty without
        // ever referencing Object by name.
        if (name is "constructor" or "defineProperty" or "defineProperties")
            _set.UsesIndirectPropertyDefinition = true;
    }

    private void VisitExpr(Expr? expr)
    {
        if (expr is null) return;
        if (expr is Expr.Set or Expr.SetIndex or Expr.CompoundSet or Expr.CompoundSetIndex
            or Expr.LogicalSet or Expr.LogicalSetIndex or Expr.PrefixIncrement or Expr.PostfixIncrement
            or Expr.SetSuper or Expr.SetPrivate or Expr.CompoundSetPrivate or Expr.LogicalSetPrivate)
        {
            _set.UsesPropertyWrites = true;
            if (expr is not (Expr.Set or Expr.LogicalSet or Expr.CompoundSet or
                Expr.PrefixIncrement { Operand: Expr.Variable } or Expr.PostfixIncrement { Operand: Expr.Variable }))
                _set.UsesOpaqueMemberWrites = true;
        }
        if (_typeMap?.Get(expr) is TypeInfo.Promise)
            _set.UsesPromise = true;
        switch (expr)
        {
            case Expr.NewTarget:
                _set.UsesNewTarget = true;
                break;
            case Expr.Variable v:
                if (_constructorReceiverReads == 0 && v.Name.Lexeme is "Object" or "Reflect")
                    _hasEscapedDescriptorOwner = true;
                if (_constructorReceiverReads == 0 && IsDateConstructor(v))
                    _set.UsesDateConstructorMutation = true;
                if (_constructorReceiverReads == 0 && (IsPromiseConstructor(v) || IsReflectObject(v)))
                    _set.UsesPromisePrototypeMutation = true;
                HandleIdentifier(v.Name.Lexeme);
                break;

            case Expr.This:
                _hasPossibleGlobalObjectSource = true;
                _set.UsesArrayMethodValues = true;
                _set.UsesObjectDefinitionRuntime = true;
                // Script `this` can expose the global Array constructor to a
                // host or callback without an explicit prototype member read.
                _set.UsesArrayReceiverScopes = true;
                break;

            case Expr.Literal { Value: "fromAsync" }:
                // Includes indirect reads via Object.getOwnPropertyDescriptor.
                _set.UsesArrayFromAsync = true;
                break;
            case Expr.Literal lit when lit.Value is System.Numerics.BigInteger:
                // `123n` literal — BigInt arithmetic helpers are needed even
                // without a bare `BigInt` identifier.
                _set.UsesBigInt = true;
                break;

            case Expr.Get g:
                TrackFieldMutationMember(g.Name.Lexeme);
                if (g.Name.Lexeme == "fromAsync")
                    _set.UsesArrayFromAsync = true;
                _readsBufferBacking |= g.Name.Lexeme == "buffer";
                MarkProcessStreamRead(g.Object, g.Name.Lexeme);
                if (_constructorReceiverReads == 0 && IsDateConstructorEscape(g))
                    _set.UsesDateConstructorMutation = true;
                if (_constructorReceiverReads == 0 && IsPromiseConstructorEscape(g))
                    _set.UsesPromisePrototypeMutation = true;
                // A held constructor or definition method can be reached without
                // a literal Object reference, including through a native receiver.
                if (g.Name.Lexeme is "Object" or "Reflect" or "constructor"
                    or "defineProperty" or "defineProperties" or "create"
                    or "__defineGetter__" or "__defineSetter__")
                    _set.UsesObjectDefinitionRuntime = true;
                if (IsArrayMethodValueName(g.Name.Lexeme))
                    _set.UsesArrayMethodValues = true;
                if (UsesArrayReceiverScope(g.Name.Lexeme))
                    _set.UsesArrayReceiverScopes = true;
                if (IsOpaqueEvaluator(g.Object, g.Name.Lexeme))
                    MarkOpaqueEvaluatorMutation();
                // crypto.X509Certificate exposes Date-valued accessors. Their
                // receiver is nominally opaque to the feature walk, so retain
                // Date support when either accessor is referenced.
                if (g.Name.Lexeme is "validFromDate" or "validToDate")
                    _set.UsesDate = true;
                // A Date-typed parameter may be the only Date value in the source.
                // Preserve its runtime helpers without treating ubiquitous method
                // spellings such as toString/valueOf as Date usage on other types.
                if (CouldTargetDateInstance(g.Object)
                    && IsDateInstanceMethodName(g.Name.Lexeme))
                    _set.UsesDate = true;
                if (g.Name.Lexeme is "Object" or "Reflect")
                    _set.UsesObjectIntegrityMutation = true;
                if (g.Name.Lexeme is "prototype" or "__proto__" or "setPrototypeOf")
                    _set.UsesClassPrototypeMutation = true;
                if (IsArrayPrototype(g) || g.Name.Lexeme == "__proto__")
                    _set.UsesArrayPrototypeMutation = true;
                if (IsPromisePrototype(g))
                    _set.UsesPromisePrototypeMutation = true;
                if (IsNumberPrototype(g))
                    _set.UsesNumberPrototypeMutation = true;
                if (IsStringPrototype(g) || g.Name.Lexeme == "__proto__")
                    _set.UsesStringPrototypeMutation = true;
                if (g.Name.Lexeme == "__proto__" && IsMathObject(g.Object))
                    _set.UsesMathMutation = true;
                if (IsRegExpPrototype(g))
                    _set.UsesRegExpPrototypeMutation = true;
                if (IsDatePrototype(g)
                    || (g.Name.Lexeme == "__proto__" && CouldTargetDateInstance(g.Object)))
                    _set.UsesDatePrototypeMutation = true;
                if (g.Name.Lexeme == "__proto__")
                    _set.UsesRegExpPrototypeMutation = true;
                if (g.Object is Expr.Variable ov)
                {
                    HandleMemberAccess(ov.Name.Lexeme, g.Name.Lexeme);
                    if (ov.Name.Lexeme is "Object" or "Reflect"
                        && g.Name.Lexeme == "setPrototypeOf")
                    {
                        _set.UsesArrayPrototypeMutation = true;
                        _set.UsesClassPrototypeMutation = true;
                    }
                    if ((ov.Name.Lexeme == "Object" && g.Name.Lexeme == "assign")
                        || (ov.Name.Lexeme == "Reflect"
                            && g.Name.Lexeme is "set" or "deleteProperty"))
                        _set.UsesArrayPrototypeMutation = true;
                    if (ov.Name.Lexeme is "Object" or "Reflect"
                        && g.Name.Lexeme == "getPrototypeOf")
                    {
                        // The returned prototype can alias Array.prototype (or
                        // Object.prototype in an array's chain) and later gain
                        // a callable `then`. Promise.all may skip its result-
                        // adoption facade only when that cannot happen.
                        _set.UsesClassPrototypeMutation = true;
                        _set.UsesArrayPrototypeMutation = true;
                        _set.UsesRegExpPrototypeMutation = true;
                        _set.UsesStringPrototypeMutation = true;
                        _set.UsesMathMutation = true;
                    }
                    if ((ov.Name.Lexeme == "Object"
                            && g.Name.Lexeme is "defineProperty" or "defineProperties" or "create")
                        || (ov.Name.Lexeme == "Reflect" && g.Name.Lexeme == "defineProperty"))
                    {
                        // Detect the member read, not only an immediate call:
                        // `const define = Object.defineProperty; define(a, ...)`
                        // has the same ability to invalidate array fast paths.
                        _set.UsesDynamicPropertyDescriptors = true;
                        _set.UsesArrayPrototypeMutation = true;
                    }
                }
                // String methods that StringEmitter routes through RegExp
                // helpers (split/replace/replaceAll/match/matchAll/search) need
                // $RegExp helpers emitted even when no /literal/ or `new RegExp`
                // appears. Conservative — flag UsesRegExp on any access of these
                // names regardless of receiver type. False positives just over-emit.
                switch (g.Name.Lexeme)
                {
                    // Intl carries a deployment dependency. A plain reference to the
                    // global object does not establish a reference to Intl.
                    case "Intl" when IsGlobalObject(g.Object):
                        _set.UsesIntl = true;
                        break;

                    // A constructor reached through the global object (`this.Date`
                    // or `globalThis.Date`) still requires the Date runtime even
                    // though no bare Date identifier appears in the syntax.
                    case "Date":
                        _set.UsesDate = true;
                        break;

                    case "split":
                    case "replace":
                    case "replaceAll":
                    case "match":
                    case "matchAll":
                    case "search":
                        _set.UsesRegExp = true;
                        break;

                    // Duck-typed Map/Set method access on `any` receivers
                    // (cross-module patterns: `import { makeSet } from './lib';
                    // s.has(x)`) routes through ILEmitter.Calls.MapMethods which
                    // unconditionally emits runtime.RequireMap().Has/Get/Set/etc. Flag
                    // both Map and Set conservatively — false positives just
                    // over-emit the small dispatch wrappers.
                    case "has":
                    case "get":
                    case "set":
                    case "delete":
                    case "entries":
                    case "keys":
                    case "values":
                    case "forEach":
                    case "size":
                    case "clear":
                        _set.UsesMap = true;
                        _set.UsesSet = true;
                        break;
                }
                VisitConstructorReceiver(g.Object);
                break;

            case Expr.SetSuper superSet:
                // Super writes reuse receiver-aware OrdinarySet, even when the
                // program does not mention Reflect or Proxy explicitly.
                _set.UsesReflect = true;
                // The receiver can gain an own method/property which shadows
                // its class prototype; do not prove class dispatch stable.
                _set.UsesClassPrototypeMutation = true;
                VisitExpr(superSet.Value);
                break;

            case Expr.AssertedAssignment assignment:
                VisitExpr(assignment.LoweredAssignment);
                break;

            case Expr.Set s:
                _set.AssignedMemberNames.Add(s.Name.Lexeme);
                MarkMutationTarget(s.Object);
                MarkGlobalPropertyMutation(s.Object, s.Name.Lexeme);
                if (CouldTargetClassMethod(s.Object, s.Name.Lexeme))
                    _set.UsesClassPrototypeMutation = true;
                if (IsDatePrototype(s.Object)
                    || (IsDateInstanceMethodName(s.Name.Lexeme)
                        && CouldTargetDateInstance(s.Object))
                    || (s.Name.Lexeme == "prototype" && IsDateConstructor(s.Object)))
                    _set.UsesDatePrototypeMutation = true;
                if (IsPromiseMutationTarget(s.Object)
                    || s.Name.Lexeme is "then" or "constructor" or "__proto__")
                    _set.UsesPromisePrototypeMutation = true;
                if (IsNumberMutationTarget(s.Object)
                    || (IsGlobalObject(s.Object) && s.Name.Lexeme == "Number"))
                    _set.UsesNumberPrototypeMutation = true;
                if (IsStringMutationTarget(s.Object)
                    || (IsGlobalObject(s.Object) && s.Name.Lexeme == "String"))
                    _set.UsesStringPrototypeMutation = true;
                if (IsMathObject(s.Object)
                    || (IsGlobalObject(s.Object) && s.Name.Lexeme == "Math"))
                    _set.UsesMathMutation = true;
                if (IsNumberConstructorMutationTarget(s.Object, s.Name.Lexeme))
                    _set.UsesNumberConstructorMutation = true;
                if (IsRegExpMutationTarget(s.Object)
                    || (IsGlobalObject(s.Object) && s.Name.Lexeme == "RegExp"))
                    _set.UsesRegExpPrototypeMutation = true;
                if (IsGlobalObject(s.Object) && s.Name.Lexeme == "parseInt")
                    _set.UsesGlobalParseIntMutation = true;
                if (IsArrayPrototype(s.Object)
                    || s.Name.Lexeme == "__proto__"
                    || (IsArrayMutatorName(s.Name.Lexeme) && CouldTargetArray(s.Object)))
                    _set.UsesArrayPrototypeMutation = true;
                if (s.Object is Expr.Variable osv)
                    HandleMemberAccess(osv.Name.Lexeme, s.Name.Lexeme);
                VisitExpr(s.Object);
                VisitExpr(s.Value);
                break;

            case Expr.GetIndex gi:
                if (gi.Index is Expr.Literal { Value: "fromAsync" }
                    || gi.Index is not Expr.Literal && IsArrayConstructor(gi.Object))
                    _set.UsesArrayFromAsync = true;
                _readsBufferBacking |= gi.Index is Expr.Literal { Value: "buffer" } or not Expr.Literal;
                if (_constructorReceiverReads == 0 && IsDateConstructorEscape(gi))
                    _set.UsesDateConstructorMutation = true;
                if (_constructorReceiverReads == 0 && IsPromiseConstructorEscape(gi))
                    _set.UsesPromisePrototypeMutation = true;
                // Opaque keys can select a constructor or descriptor mutator.
                _set.UsesObjectDefinitionRuntime = true;
                if (gi.Index is Expr.Literal { Value: "prototype" or "__proto__" or "setPrototypeOf" })
                    _set.UsesClassPrototypeMutation = true;
                else if (gi.Index is not Expr.Literal &&
                    _typeMap?.Get(gi.Index) is not (TypeInfo.NumberLiteral or TypeInfo.Primitive { Type: TokenType.TYPE_NUMBER }))
                {
                    // A computed key can expose a prototype or extract a method
                    // writer such as Object.assign through an untyped alias.
                    var owner = _typeMap?.Get(ExpressionUnwrapper.Unwrap(gi.Object));
                    if (owner is TypeInfo.Class or TypeInfo.MutableClass)
                        _set.UsesClassPrototypeMutation = true;
                    if (owner is null or TypeInfo.Any or TypeInfo.Unknown)
                        _hasOpaqueMemberRead = true;
                }
                if (gi.Index is Expr.Literal { Value: string arrayMember }
                        ? IsArrayMethodValueName(arrayMember)
                        : gi.Index is not Expr.Literal)
                    _set.UsesArrayMethodValues = true;
                if (gi.Index is Expr.Literal { Value: string scopedArrayMember }
                        ? UsesArrayReceiverScope(scopedArrayMember)
                        : gi.Index is not Expr.Literal)
                    _set.UsesArrayReceiverScopes = true;
                if (gi.Index is Expr.Literal { Value: string indexedMember }
                    && IsOpaqueEvaluator(gi.Object, indexedMember))
                    MarkOpaqueEvaluatorMutation();
                if (gi.Index is Expr.Literal { Value: "validFromDate" or "validToDate" })
                    _set.UsesDate = true;
                if (IsDatePrototype(gi))
                    _set.UsesDatePrototypeMutation = true;
                if (IsPromisePrototype(gi))
                    _set.UsesPromisePrototypeMutation = true;
                if (IsArrayPrototype(gi) || gi.Index is Expr.Literal { Value: "__proto__" })
                    _set.UsesArrayPrototypeMutation = true;
                if (IsStringPrototype(gi))
                    _set.UsesStringPrototypeMutation = true;
                if (gi.Index is Expr.Literal { Value: string computedGlobalName })
                {
                    TrackFieldMutationMember(computedGlobalName);
                    MarkProcessStreamRead(gi.Object, computedGlobalName);
                    // Computed global-object constructor access, e.g.
                    // `this["Date"]`, is semantically the same feature trigger
                    // as the corresponding named member access.
                    HandleIdentifier(computedGlobalName);
                }
                else if (gi.Index is not Expr.Literal && !_set.UsesIntl && !_hasComputedIntlCandidate
                    && GlobalEvaluatorProvenanceAnalysis.CouldBePropertyKey(gi.Index, _typeMap, "Intl"))
                {
                    if (_typeMap is not null)
                        _hasComputedIntlCandidate = true;
                    else
                        _set.UsesIntl = IsGlobalObject(gi.Object);
                }
                if (IsGlobalBuiltin(gi.Object, "Object") || IsReflectObject(gi.Object))
                {
                    // Computed access may resolve to defineProperty at runtime.
                    _set.UsesDynamicPropertyDescriptors = true;
                    if (gi.Index is not Expr.Literal)
                    {
                        _set.UsesComputedClassMemberWrites = true;
                        _set.UsesClassPrototypeMutation = true;
                    }
                    _set.UsesArrayPrototypeMutation = true;
                    // It may also resolve to getPrototypeOf, yielding an alias
                    // to the RegExp prototype that a later write can mutate.
                    _set.UsesRegExpPrototypeMutation = true;
                }
                if (gi.Object is Expr.Variable indexedPrototypeOwner
                    && indexedPrototypeOwner.Name.Lexeme is "Object" or "Reflect"
                    && gi.Index is Expr.Literal { Value: "setPrototypeOf" })
                {
                    _set.UsesArrayPrototypeMutation = true;
                    _set.UsesClassPrototypeMutation = true;
                }
                VisitConstructorReceiver(gi.Object);
                // Only the constructor used as the receiver is a safe read.
                // Its key can independently pass a constructor to guest code,
                // as in globalThis[(alter(Promise), "Promise")].resolve.
                int receiverReads = _constructorReceiverReads;
                _constructorReceiverReads = 0;
                try { VisitExpr(gi.Index); }
                finally { _constructorReceiverReads = receiverReads; }
                break;
            case Expr.SetIndex si:
                MarkMutationTarget(si.Object);
                TrackIndexedMemberWrite(si.Object, si.Index);
                if (si.Index is Expr.Literal { Value: string methodName }
                        ? CouldTargetClassMethod(si.Object, methodName)
                        : IsClassInstance(si.Object))
                    _set.UsesClassPrototypeMutation = true;
                if (IsDatePrototype(si.Object)
                    || (CouldTargetDateInstance(si.Object)
                        && (si.Index is not Expr.Literal { Value: string dateSetIndexMember }
                            || IsDateInstanceMethodName(dateSetIndexMember))))
                    _set.UsesDatePrototypeMutation = true;
                if (IsPromiseMutationTarget(si.Object)
                    || si.Index is Expr.Literal
                    {
                        Value: "then" or "constructor" or "__proto__"
                    })
                    _set.UsesPromisePrototypeMutation = true;
                if (IsNumberMutationTarget(si.Object)
                    || (IsGlobalObject(si.Object)
                        && si.Index is Expr.Literal { Value: "Number" }))
                    _set.UsesNumberPrototypeMutation = true;
                if (IsStringMutationTarget(si.Object)
                    || (IsGlobalObject(si.Object)
                        && si.Index is Expr.Literal { Value: "String" }))
                    _set.UsesStringPrototypeMutation = true;
                if (IsMathObject(si.Object)
                    || (IsGlobalObject(si.Object)
                        && si.Index is Expr.Literal { Value: "Math" }))
                    _set.UsesMathMutation = true;
                if (si.Index is Expr.Literal { Value: string setIndexNumberProperty }
                    && IsNumberConstructorMutationTarget(
                        si.Object, setIndexNumberProperty))
                    _set.UsesNumberConstructorMutation = true;
                if (IsRegExpMutationTarget(si.Object)
                    || (IsGlobalObject(si.Object)
                        && si.Index is Expr.Literal { Value: "RegExp" }))
                    _set.UsesRegExpPrototypeMutation = true;
                if (IsGlobalObject(si.Object)
                    && si.Index is Expr.Literal { Value: "parseInt" })
                    _set.UsesGlobalParseIntMutation = true;
                if (IsArrayPrototype(si.Object) || si.Index is Expr.Literal { Value: "__proto__" })
                    _set.UsesArrayPrototypeMutation = true;
                else if (CouldWriteArrayMethod(si.Object, si.Index))
                {
                    if (IsComputedPromiseReset(si, _typeMap))
                        _hasComputedPromiseReset = true;
                    else
                        _set.UsesArrayPrototypeMutation = true;
                }
                VisitExpr(si.Object);
                VisitExpr(si.Index);
                VisitExpr(si.Value);
                break;

            case Expr.Call c:
                if (c.Callee is Expr.Variable { Name.Lexeme: "<array-binding>" })
                    _set.UsesArrayBinding = true;
                if (c.Callee is Expr.Variable withHelper && withHelper.Name.Lexeme.StartsWith("<with:", StringComparison.Ordinal))
                    _set.UsesWithEnvironment = true;
                if (c.Callee is Expr.Get { Name.Lexeme: "call", Object: Expr.Get method }
                    && method.Name.Lexeme is not ("findLast" or "findLastIndex")
                    && UsesArrayReceiverScope(method.Name.Lexeme))
                    _set.UsesInlineArrayPrototypeScopes = true;
                if (c.Arguments.Count > 0 && IsGlobalObject(c.Arguments[0]) && c.Callee is Expr.Get
                    { Object: Expr.Variable { Name.Lexeme: "Object" or "Reflect" },
                      Name.Lexeme: "defineProperty" or "defineProperties" or "set" or "deleteProperty" or "assign" })
                    _set.UsesArrayConstructorMutation = true;
                if (c.Callee is Expr.Variable { Name.Lexeme: "eval" })
                {
                    _set.UsesArrayConstructorMutation = true;
                    _set.UsesDatePrototypeMutation = true;
                    _set.UsesPromisePrototypeMutation = true;
                    _set.UsesNumberPrototypeMutation = true;
                    _set.UsesNumberConstructorMutation = true;
                    _set.UsesRegExpPrototypeMutation = true;
                    _set.UsesStringPrototypeMutation = true;
                    _set.UsesMathMutation = true;
                    _set.UsesGlobalParseIntMutation = true;
                }
                if (c.Callee is Expr.Get
                    {
                        Object: Expr.Variable { Name.Lexeme: "Object" or "Reflect" },
                        Name.Lexeme: "setPrototypeOf"
                    })
                {
                    // Alias tracking for prototype objects is deliberately not
                    // attempted here. Any explicit prototype-chain mutation API
                    // disables the direct append path for the whole program.
                    _set.UsesArrayPrototypeMutation = true;
                    _set.UsesClassPrototypeMutation = true;
                }
                if (c.Callee is Expr.Get
                    {
                        Object: Expr.Variable { Name.Lexeme: "Object" or "Reflect" },
                        Name.Lexeme: "assign" or "defineProperty" or "defineProperties"
                            or "set" or "deleteProperty" or "setPrototypeOf"
                    })
                {
                    _set.UsesDateConstructorMutation = true;
                    // Aliases can hide either Promise.prototype or an intrinsic
                    // promise receiver from this syntax-only pass. Retaining
                    // value dispatch is conservative and preserves observability.
                    _set.UsesPromisePrototypeMutation = true;
                    _set.UsesNumberPrototypeMutation = true;
                    _set.UsesNumberConstructorMutation = true;
                    _set.UsesRegExpPrototypeMutation = true;
                    _set.UsesStringPrototypeMutation = true;
                    _set.UsesMathMutation = true;
                    _set.UsesGlobalParseIntMutation = true;
                }
                if (c.Callee is not Expr.Variable directSourceCall ||
                    !_sourceFunctions.Contains(directSourceCall.Name.Lexeme))
                {
                    foreach (var argument in c.Arguments)
                        MarkPotentiallyMaterialized(argument);
                }
                if (c.Arguments.Count > 0 && c.Callee is Expr.Get
                    {
                        Object: Expr.Variable { Name.Lexeme: "Object" },
                        Name.Lexeme: "assign" or "defineProperty" or "defineProperties"
                    })
                    MarkMutationTarget(c.Arguments[0]);
                if (c.Arguments.Count > 0 && c.Callee is Expr.Get
                    {
                        Object: Expr.Variable { Name.Lexeme: "Reflect" },
                        Name.Lexeme: "set" or "deleteProperty" or "defineProperty"
                    })
                    MarkMutationTarget(c.Arguments[0]);
                if (_typeMap is not null
                    && c.Arguments.Count == 1
                    && c.Callee is Expr.Get
                    {
                        Object: Expr.Variable { Name.Lexeme: "JSON" },
                        Name.Lexeme: "stringify",
                        Optional: false
                    }
                    && JsonSerializationShapeAnalyzer.TryAnalyze(
                        _typeMap.Get(c.Arguments[0]), out var jsonShape)
                    && JsonSerializationShapeAnalyzer.IsClosed(jsonShape))
                {
                    CollectClosedJsonRecordShapes(jsonShape);
                }
                if (c.Arguments.Count > 0
                    && c.Callee is Expr.Get
                    {
                        Object: Expr.Variable { Name.Lexeme: "Object" or "Reflect" },
                        Name.Lexeme: "assign" or "defineProperty" or "defineProperties"
                            or "set" or "deleteProperty" or "setPrototypeOf"
                    }
                    && (IsDatePrototype(c.Arguments[0])
                        || CouldTargetDateInstance(c.Arguments[0])))
                {
                    _set.UsesDatePrototypeMutation = true;
                }
                if (c.Arguments.Count > 0
                    && c.Callee is Expr.Get
                    {
                        Object: Expr.Variable { Name.Lexeme: "Object" or "Reflect" },
                        Name.Lexeme: "getPrototypeOf"
                    }
                    && CouldTargetDateInstance(c.Arguments[0]))
                {
                    _set.UsesDatePrototypeMutation = true;
                }
                if (c.Callee is Expr.Variable cv && cv.Name.Lexeme == "require")
                {
                    _set.UsesCjsRequire = true;
                    if (c.Arguments.Count >= 1 && c.Arguments[0] is Expr.Literal lit
                        && lit.Value is string modPath)
                    {
                        HandleModulePath(modPath);
                    }
                }
                // Constant direct/indirect eval is parsed again during callable discovery
                // and emitted as its exact AST when it is expression-only. Detect
                // runtime features in that source now, before runtime types are
                // emitted; otherwise an eval-contained regex (for example) reaches
                // EmitRegexLiteral with its constructor helper never defined.
                if (IsPossibleEval(c.Callee)
                    && c.Arguments.Count > 0
                    && c.Arguments[0] is Expr.Literal { Value: string evalSource })
                {
                    try
                    {
                        foreach (var statement in c.PreparedEvalStatements
                            ?? new Parser(new Lexer(evalSource).ScanTokens()).ParseOrThrow())
                            VisitStmt(statement);
                    }
                    catch
                    {
                        // Runtime eval remains responsible for syntax errors.
                    }
                }
                VisitExpr(c.Callee);
                foreach (var argument in c.Arguments) VisitArgument(argument);
                break;

            case Expr.New n:
                foreach (var argument in n.Arguments)
                    MarkPotentiallyMaterialized(argument);
                if (IsPromiseConstructor(n.Callee)) VisitConstructorReceiver(n.Callee);
                else VisitExpr(n.Callee);
                foreach (var argument in n.Arguments) VisitArgument(argument);
                break;

            case Expr.Assign asg:
                if (asg.Name.Lexeme == "DOMException")
                    _set.UsesDomException = true;
                if (asg.Name.Lexeme == "Array")
                    _set.UsesArrayConstructorMutation = true;
                if (asg.Name.Lexeme == "Date")
                    _set.UsesDateConstructorMutation = true;
                TrackGlobalObjectAlias(asg.Name.Lexeme, asg.Value);
                TrackNumberAlias(asg.Name.Lexeme, asg.Value);
                TrackStringAlias(asg.Name.Lexeme, asg.Value);
                TrackArrayAliases(asg.Name.Lexeme, asg.Value);
                TrackMathAlias(asg.Name.Lexeme, asg.Value);
                TrackDateAlias(asg.Name.Lexeme, asg.Value);
                TrackRegExpAlias(asg.Name.Lexeme, asg.Value);
                if (asg.Name.Lexeme == "Promise")
                    _set.UsesPromisePrototypeMutation = true;
                if (asg.Name.Lexeme == "Number")
                {
                    _set.UsesNumberPrototypeMutation = true;
                    _set.UsesNumberConstructorMutation = true;
                }
                if (asg.Name.Lexeme == "RegExp")
                    _set.UsesRegExpPrototypeMutation = true;
                if (asg.Name.Lexeme == "String")
                    _set.UsesStringPrototypeMutation = true;
                if (asg.Name.Lexeme == "Math")
                    _set.UsesMathMutation = true;
                if (asg.Name.Lexeme == "parseInt")
                    _set.UsesGlobalParseIntMutation = true;
                if (_opaqueValueBindings.Contains(asg.Name.Lexeme) || IsOpaqueCheckedBinding(asg.Name))
                    MarkPotentiallyMaterialized(asg.Value);
                VisitExpr(asg.Value);
                break;
            case Expr.CompoundAssign ca:
                if (ca.Name.Lexeme == "DOMException")
                    _set.UsesDomException = true;
                if (ca.Name.Lexeme == "Number")
                {
                    _set.UsesNumberPrototypeMutation = true;
                    _set.UsesNumberConstructorMutation = true;
                }
                if (ca.Name.Lexeme == "RegExp")
                    _set.UsesRegExpPrototypeMutation = true;
                if (ca.Name.Lexeme == "String")
                    _set.UsesStringPrototypeMutation = true;
                if (ca.Name.Lexeme == "Math")
                    _set.UsesMathMutation = true;
                if (ca.Name.Lexeme == "parseInt")
                    _set.UsesGlobalParseIntMutation = true;
                VisitExpr(ca.Value);
                break;
            case Expr.CompoundSet cs:
                MarkMutationTarget(cs.Object);
                _set.AssignedMemberNames.Add(cs.Name.Lexeme);
                MarkGlobalPropertyMutation(cs.Object, cs.Name.Lexeme);
                if (IsPromiseMutationTarget(cs.Object)
                    || cs.Name.Lexeme is "then" or "constructor" or "__proto__")
                    _set.UsesPromisePrototypeMutation = true;
                if (IsNumberMutationTarget(cs.Object)
                    || (IsGlobalObject(cs.Object) && cs.Name.Lexeme == "Number"))
                    _set.UsesNumberPrototypeMutation = true;
                if (IsStringMutationTarget(cs.Object)
                    || (IsGlobalObject(cs.Object) && cs.Name.Lexeme == "String"))
                    _set.UsesStringPrototypeMutation = true;
                if (IsMathObject(cs.Object)
                    || (IsGlobalObject(cs.Object) && cs.Name.Lexeme == "Math"))
                    _set.UsesMathMutation = true;
                if (IsNumberConstructorMutationTarget(cs.Object, cs.Name.Lexeme))
                    _set.UsesNumberConstructorMutation = true;
                if (IsRegExpMutationTarget(cs.Object))
                    _set.UsesRegExpPrototypeMutation = true;
                if (IsDatePrototype(cs.Object)
                    || (IsDateInstanceMethodName(cs.Name.Lexeme)
                        && CouldTargetDateInstance(cs.Object)))
                    _set.UsesDatePrototypeMutation = true;
                if (IsGlobalObject(cs.Object) && cs.Name.Lexeme == "parseInt")
                    _set.UsesGlobalParseIntMutation = true;
                if (IsArrayMutatorName(cs.Name.Lexeme) && CouldTargetArray(cs.Object))
                    _set.UsesArrayPrototypeMutation = true;
                VisitExpr(cs.Object);
                VisitExpr(cs.Value);
                break;
            case Expr.CompoundSetIndex csi:
                MarkMutationTarget(csi.Object);
                TrackIndexedMemberWrite(csi.Object, csi.Index);
                if (IsPromiseMutationTarget(csi.Object)
                    || csi.Index is Expr.Literal
                    {
                        Value: "then" or "constructor" or "__proto__"
                    })
                    _set.UsesPromisePrototypeMutation = true;
                if (IsNumberMutationTarget(csi.Object)
                    || (IsGlobalObject(csi.Object)
                        && csi.Index is Expr.Literal { Value: "Number" }))
                    _set.UsesNumberPrototypeMutation = true;
                if (IsStringMutationTarget(csi.Object)
                    || (IsGlobalObject(csi.Object)
                        && csi.Index is Expr.Literal { Value: "String" }))
                    _set.UsesStringPrototypeMutation = true;
                if (IsMathObject(csi.Object)
                    || (IsGlobalObject(csi.Object)
                        && csi.Index is Expr.Literal { Value: "Math" }))
                    _set.UsesMathMutation = true;
                if (csi.Index is Expr.Literal { Value: string compoundNumberProperty }
                    && IsNumberConstructorMutationTarget(
                        csi.Object, compoundNumberProperty))
                    _set.UsesNumberConstructorMutation = true;
                if (IsRegExpMutationTarget(csi.Object))
                    _set.UsesRegExpPrototypeMutation = true;
                if (IsDatePrototype(csi.Object)
                    || (CouldTargetDateInstance(csi.Object)
                        && (csi.Index is not Expr.Literal { Value: string dateCompoundIndexMember }
                            || IsDateInstanceMethodName(dateCompoundIndexMember))))
                    _set.UsesDatePrototypeMutation = true;
                if (IsGlobalObject(csi.Object)
                    && csi.Index is Expr.Literal { Value: "parseInt" })
                    _set.UsesGlobalParseIntMutation = true;
                if (CouldWriteArrayMethod(csi.Object, csi.Index))
                    _set.UsesArrayPrototypeMutation = true;
                VisitExpr(csi.Object);
                VisitExpr(csi.Index);
                VisitExpr(csi.Value);
                break;
            case Expr.LogicalAssign la:
                if (la.Name.Lexeme == "DOMException")
                    _set.UsesDomException = true;
                if (_opaqueValueBindings.Contains(la.Name.Lexeme) || IsOpaqueCheckedBinding(la.Name))
                    MarkPotentiallyMaterialized(la.Value);
                if (la.Name.Lexeme == "Number")
                {
                    _set.UsesNumberPrototypeMutation = true;
                    _set.UsesNumberConstructorMutation = true;
                }
                if (la.Name.Lexeme == "RegExp")
                    _set.UsesRegExpPrototypeMutation = true;
                if (la.Name.Lexeme == "String")
                    _set.UsesStringPrototypeMutation = true;
                if (la.Name.Lexeme == "Math")
                    _set.UsesMathMutation = true;
                if (la.Name.Lexeme == "parseInt")
                    _set.UsesGlobalParseIntMutation = true;
                VisitExpr(la.Value);
                break;
            case Expr.LogicalSet ls:
                MarkMutationTarget(ls.Object);
                _set.AssignedMemberNames.Add(ls.Name.Lexeme);
                MarkGlobalPropertyMutation(ls.Object, ls.Name.Lexeme);
                if (IsPromiseMutationTarget(ls.Object)
                    || ls.Name.Lexeme is "then" or "constructor" or "__proto__")
                    _set.UsesPromisePrototypeMutation = true;
                if (IsNumberMutationTarget(ls.Object)
                    || (IsGlobalObject(ls.Object) && ls.Name.Lexeme == "Number"))
                    _set.UsesNumberPrototypeMutation = true;
                if (IsStringMutationTarget(ls.Object)
                    || (IsGlobalObject(ls.Object) && ls.Name.Lexeme == "String"))
                    _set.UsesStringPrototypeMutation = true;
                if (IsMathObject(ls.Object)
                    || (IsGlobalObject(ls.Object) && ls.Name.Lexeme == "Math"))
                    _set.UsesMathMutation = true;
                if (IsNumberConstructorMutationTarget(ls.Object, ls.Name.Lexeme))
                    _set.UsesNumberConstructorMutation = true;
                if (IsRegExpMutationTarget(ls.Object))
                    _set.UsesRegExpPrototypeMutation = true;
                if (IsDatePrototype(ls.Object)
                    || (IsDateInstanceMethodName(ls.Name.Lexeme)
                        && CouldTargetDateInstance(ls.Object)))
                    _set.UsesDatePrototypeMutation = true;
                if (IsGlobalObject(ls.Object) && ls.Name.Lexeme == "parseInt")
                    _set.UsesGlobalParseIntMutation = true;
                if (IsArrayMutatorName(ls.Name.Lexeme) && CouldTargetArray(ls.Object))
                    _set.UsesArrayPrototypeMutation = true;
                VisitExpr(ls.Object);
                VisitExpr(ls.Value);
                break;
            case Expr.LogicalSetIndex lsi:
                MarkMutationTarget(lsi.Object);
                TrackIndexedMemberWrite(lsi.Object, lsi.Index);
                if (IsPromiseMutationTarget(lsi.Object)
                    || lsi.Index is Expr.Literal
                    {
                        Value: "then" or "constructor" or "__proto__"
                    })
                    _set.UsesPromisePrototypeMutation = true;
                if (IsNumberMutationTarget(lsi.Object)
                    || (IsGlobalObject(lsi.Object)
                        && lsi.Index is Expr.Literal { Value: "Number" }))
                    _set.UsesNumberPrototypeMutation = true;
                if (IsStringMutationTarget(lsi.Object)
                    || (IsGlobalObject(lsi.Object)
                        && lsi.Index is Expr.Literal { Value: "String" }))
                    _set.UsesStringPrototypeMutation = true;
                if (IsMathObject(lsi.Object)
                    || (IsGlobalObject(lsi.Object)
                        && lsi.Index is Expr.Literal { Value: "Math" }))
                    _set.UsesMathMutation = true;
                if (lsi.Index is Expr.Literal { Value: string logicalNumberProperty }
                    && IsNumberConstructorMutationTarget(
                        lsi.Object, logicalNumberProperty))
                    _set.UsesNumberConstructorMutation = true;
                if (IsRegExpMutationTarget(lsi.Object))
                    _set.UsesRegExpPrototypeMutation = true;
                if (IsDatePrototype(lsi.Object)
                    || (CouldTargetDateInstance(lsi.Object)
                        && (lsi.Index is not Expr.Literal { Value: string dateLogicalIndexMember }
                            || IsDateInstanceMethodName(dateLogicalIndexMember))))
                    _set.UsesDatePrototypeMutation = true;
                if (IsGlobalObject(lsi.Object)
                    && lsi.Index is Expr.Literal { Value: "parseInt" })
                    _set.UsesGlobalParseIntMutation = true;
                if (CouldWriteArrayMethod(lsi.Object, lsi.Index))
                    _set.UsesArrayPrototypeMutation = true;
                VisitExpr(lsi.Object);
                VisitExpr(lsi.Index);
                VisitExpr(lsi.Value);
                break;

            case Expr.Binary b:
                VisitExpr(b.Left);
                VisitExpr(b.Right);
                break;
            case Expr.Logical lg:
                VisitExpr(lg.Left);
                VisitExpr(lg.Right);
                break;
            case Expr.NullishCoalescing nc:
                VisitExpr(nc.Left);
                VisitExpr(nc.Right);
                break;
            case Expr.Ternary t:
                VisitExpr(t.Condition);
                VisitExpr(t.ThenBranch);
                VisitExpr(t.ElseBranch);
                break;
            case Expr.Comma cm:
                VisitExpr(cm.Left);
                VisitExpr(cm.Right);
                break;
            case Expr.DestructuringAssign da:
                _set.UsesObjectDefinitionRuntime = true;
                // Walk the lowered assignment statements so a feature inside the rhs/targets
                // (e.g. eval/Proxy in the source expression) is still detected (#754).
                foreach (var s in da.Assignments)
                    VisitStmt(s);
                VisitExpr(da.ResultValue);
                break;
            case Expr.Grouping gr:
                VisitExpr(gr.Expression);
                break;
            case Expr.Unary u:
                VisitExpr(u.Right);
                break;
            case Expr.Delete d:
                if (d.Operand is not Expr.Get)
                    _set.DeletedPropertyNames = null;
                if (d.Operand is Expr.Get deletedProperty)
                {
                    _set.DeletedPropertyNames?.Add(deletedProperty.Name.Lexeme);
                    MarkMutationTarget(deletedProperty.Object);
                    MarkGlobalPropertyMutation(
                        deletedProperty.Object, deletedProperty.Name.Lexeme);
                    if (IsPromiseMutationTarget(deletedProperty.Object)
                        || deletedProperty.Name.Lexeme is "then" or "constructor" or "__proto__")
                        _set.UsesPromisePrototypeMutation = true;
                    if (IsNumberMutationTarget(deletedProperty.Object)
                        || (IsGlobalObject(deletedProperty.Object)
                            && deletedProperty.Name.Lexeme == "Number"))
                        _set.UsesNumberPrototypeMutation = true;
                    if (IsNumberConstructorMutationTarget(
                            deletedProperty.Object, deletedProperty.Name.Lexeme))
                        _set.UsesNumberConstructorMutation = true;
                    if (IsRegExpMutationTarget(deletedProperty.Object))
                        _set.UsesRegExpPrototypeMutation = true;
                    if (IsDatePrototype(deletedProperty.Object)
                        || (IsDateInstanceMethodName(deletedProperty.Name.Lexeme)
                            && CouldTargetDateInstance(deletedProperty.Object)))
                        _set.UsesDatePrototypeMutation = true;
                    if (IsGlobalObject(deletedProperty.Object)
                        && deletedProperty.Name.Lexeme == "parseInt")
                        _set.UsesGlobalParseIntMutation = true;
                    if (IsArrayMutatorName(deletedProperty.Name.Lexeme)
                        && CouldTargetArray(deletedProperty.Object))
                        _set.UsesArrayPrototypeMutation = true;
                }
                else if (d.Operand is Expr.GetIndex deletedIndex)
                {
                    MarkMutationTarget(deletedIndex.Object);
                    if (deletedIndex.Index is Expr.Literal { Value: string deletedMember })
                        MarkGlobalPropertyMutation(deletedIndex.Object, deletedMember);
                    if (IsPromiseMutationTarget(deletedIndex.Object)
                        || deletedIndex.Index is Expr.Literal
                        {
                            Value: "then" or "constructor" or "__proto__"
                        })
                        _set.UsesPromisePrototypeMutation = true;
                    if (IsNumberMutationTarget(deletedIndex.Object)
                        || (IsGlobalObject(deletedIndex.Object)
                            && deletedIndex.Index is Expr.Literal { Value: "Number" }))
                        _set.UsesNumberPrototypeMutation = true;
                    if (deletedIndex.Index is Expr.Literal
                        { Value: string deletedNumberProperty }
                        && IsNumberConstructorMutationTarget(
                            deletedIndex.Object, deletedNumberProperty))
                        _set.UsesNumberConstructorMutation = true;
                    if (IsRegExpMutationTarget(deletedIndex.Object))
                        _set.UsesRegExpPrototypeMutation = true;
                    if (IsDatePrototype(deletedIndex.Object)
                        || (CouldTargetDateInstance(deletedIndex.Object)
                            && (deletedIndex.Index is not Expr.Literal { Value: string dateDeletedIndexMember }
                                || IsDateInstanceMethodName(dateDeletedIndexMember))))
                        _set.UsesDatePrototypeMutation = true;
                    if (IsGlobalObject(deletedIndex.Object)
                        && deletedIndex.Index is Expr.Literal { Value: "parseInt" })
                        _set.UsesGlobalParseIntMutation = true;
                    if (CouldWriteArrayMethod(deletedIndex.Object, deletedIndex.Index))
                        _set.UsesArrayPrototypeMutation = true;
                }
                else
                    _set.PotentiallyMaterializesUnknownCompactObjectRecordShape = true;
                VisitExpr(d.Operand);
                break;
            case Expr.PrefixIncrement pi:
                MarkMutationOperand(pi.Operand);
                VisitExpr(pi.Operand);
                break;
            case Expr.PostfixIncrement po:
                MarkMutationOperand(po.Operand);
                VisitExpr(po.Operand);
                break;
            case Expr.GetPrivate gp:
                VisitExpr(gp.Object);
                break;
            case Expr.PrivateIn presence:
                VisitExpr(presence.Object);
                break;
            case Expr.SetPrivate sp:
                VisitExpr(sp.Object);
                VisitExpr(sp.Value);
                break;
            case Expr.CompoundSetPrivate privateCompound:
                VisitExpr(privateCompound.Object);
                VisitExpr(privateCompound.Value);
                break;
            case Expr.LogicalSetPrivate privateLogical:
                VisitExpr(privateLogical.Object);
                VisitExpr(privateLogical.Value);
                break;
            case Expr.CallPrivate cp:
                VisitExpr(cp.Object);
                foreach (var a in cp.Arguments) VisitExpr(a);
                break;

            case Expr.ArrayLiteral al:
                foreach (var e in al.Elements) VisitExpr(e);
                break;
            case Expr.ObjectLiteral ol:
                if (ol.Properties.Any(property => property.IsPrototypeSetter
                        || property.IsSpread || property.Key is Expr.ComputedKey
                        || property.Kind is Expr.ObjectPropertyKind.Getter or Expr.ObjectPropertyKind.Setter))
                    _set.UsesObjectDefinitionRuntime = true;
                if (ol.Properties.Any(property => property.IsPrototypeSetter))
                    _set.UsesClassPrototypeMutation = true;
                // Small plain records can use the emitted slot-backed ordinary-object
                // carrier. This is deliberately only an emission gate; the literal
                // emitter repeats the full key/duplicate validation before selecting it.
                if (ol.Properties.Count is >= 1 and <= 4 && ol.Properties.All(prop =>
                        !prop.IsSpread && !prop.IsPrototypeSetter &&
                        prop.Key is not Expr.ComputedKey &&
                        prop.Kind == Expr.ObjectPropertyKind.Value))
                {
                    _set.UsesCompactObjectRecords = true;
                    if (_typeMap is not null &&
                        JsonSerializationShapeAnalyzer.TryAnalyzeCompactObjectLiteral(
                            ol, _typeMap, _canonicalCompactRecordShapes.Values,
                            out var compactShape))
                    {
                        if (!_set.CompactObjectRecordShapeFingerprints.TryGetValue(
                                compactShape.Fields.Count, out var shapes))
                        {
                            shapes = [];
                            _set.CompactObjectRecordShapeFingerprints.Add(
                                compactShape.Fields.Count, shapes);
                        }
                        string fingerprint = JsonSerializationShapeAnalyzer.Fingerprint(compactShape);
                        shapes.Add(fingerprint);
                        _set.CompactObjectRecordShapes.TryAdd(fingerprint, compactShape);
                        if (compactShape.Fields.Count == 2 &&
                            compactShape.Fields.Any(field => field.Key == "value" &&
                                field.Value is JsonSerializationShape.Number) &&
                            compactShape.Fields.Any(field => field.Key == "done" &&
                                field.Value is JsonSerializationShape.Boolean))
                            _set.CompactObjectRecordIteratorResultShapes.Add(fingerprint);
                        if (_set.CompactObjectRecordStablePushLiterals.Contains(ol))
                            _set.CompactObjectRecordStablePushShapes.Add(fingerprint);
                        AnalyzeCompactRecordSelfFields(ol, compactShape, fingerprint);
                    }
                }
                foreach (var prop in ol.Properties)
                {
                    if (prop.Key is Expr.IdentifierKey { Name.Lexeme: "push" } or Expr.LiteralKey { Literal.Literal: "push" }
                        || prop.Key is Expr.ComputedKey key &&
                            GlobalEvaluatorProvenanceAnalysis.CouldBePropertyKey(key.Expression, _typeMap, "push"))
                        _set.HasObjectLiteralPush = true;
                    if (prop.IsSpread || prop.IsPrototypeSetter)
                        MarkPotentiallyMaterialized(prop.Value);
                    if (prop.Key is Expr.ComputedKey computed)
                        VisitExpr(computed.Expression);
                    VisitExpr(prop.Value);
                }
                break;

            case Expr.ArrowFunction af:
                if (af.IsAsync)
                {
                    _set.UsesPromise = true;
                    if (af.IsGenerator)
                        _set.UsesAsyncGenerator = true;
                }
                foreach (var ap in af.Parameters)
                    if (ap.DefaultValue is not null) VisitExpr(ap.DefaultValue);
                TrackPlainParameters(af.Parameters);
                if (af.ExpressionBody is not null) VisitExpr(af.ExpressionBody);
                if (af.BlockBody is not null)
                    VisitStatementList(af.BlockBody);
                break;

            case Expr.TemplateLiteral tl:
                foreach (var e in tl.Expressions) VisitExpr(e);
                break;
            case Expr.TaggedTemplateLiteral ttl:
                VisitExpr(ttl.Tag);
                foreach (var e in ttl.Expressions) VisitExpr(e);
                break;
            case Expr.Spread sp2:
                MarkPotentiallyMaterialized(sp2.Expression);
                VisitExpr(sp2.Expression);
                break;
            case Expr.Instantiation instantiation:
                VisitExpr(instantiation.Expression);
                break;
            case Expr.TypeAssertion ta:
                if (ChangesStructuralView(_typeMap?.Get(ta.Expression), _typeMap?.Get(ta)))
                    MarkPotentiallyMaterialized(ta.Expression);
                VisitExpr(ta.Expression);
                break;
            case Expr.Satisfies sat:
                VisitExpr(sat.Expression);
                break;
            case Expr.Await aw:
                _set.UsesPromise = true;
                VisitExpr(aw.Expression);
                break;
            case Expr.DynamicImport dimp:
                _set.UsesPromise = true;
                _set.UsesDynamicImport = true;
                _set.UsesModuleNamespaces = true;
                _set.PotentiallyMaterializesUnknownCompactObjectRecordShape = true;
                VisitExpr(dimp.PathExpression);
                if (dimp.PathExpression is Expr.Literal lit2 && lit2.Value is string p)
                    HandleModulePath(p);
                break;
            case Expr.Yield y:
                if (y.IsDelegating) _set.UsesYieldStar = true;
                if (y.Value is not null) VisitExpr(y.Value);
                break;
            case Expr.NonNullAssertion nn:
                VisitExpr(nn.Expression);
                break;
            case Expr.ClassExpr ce:
                _set.UsesUserClasses = true;
                if (ce.Methods.Any(method => !method.IsStatic && method.ComputedKey is { } key && IsSymbolIterator(key)))
                    _set.UsesArrayPrototypeMutation = true;
                foreach (var expression in ClassDefinitionExpressions.Enumerate(ce))
                    VisitExpr(expression);
                foreach (var m in ce.Methods)
                {
                    if (m.IsAsync)
                    {
                        _set.UsesPromise = true;
                        if (m.IsGenerator)
                            _set.UsesAsyncGenerator = true;
                    }
                    foreach (var mp in m.Parameters)
                        if (mp.DefaultValue is not null) VisitExpr(mp.DefaultValue);
                    if (m.Body is not null)
                        foreach (var s in m.Body) VisitStmt(s);
                }
                foreach (var f in ce.Fields)
                    if (f.Initializer is not null) VisitExpr(f.Initializer);
                if (ce.AutoAccessors is not null)
                    foreach (var accessor in ce.AutoAccessors) VisitStmt(accessor);
                if (ce.Accessors is not null)
                    foreach (var a in ce.Accessors)
                        foreach (var s in a.Body) VisitStmt(s);
                if (ce.StaticInitializers is not null)
                    foreach (var block in ce.StaticInitializers.OfType<Stmt.StaticBlock>())
                        VisitStmt(block);
                break;

            case Expr.RegexLiteral:
                // Regex literal /pattern/flags — needs $TSRegExp emission.
                _set.UsesRegExp = true;
                break;

            // Leaves with no nested expressions worth walking.
            default:
                break;
        }
    }

    private void AnalyzeCompactRecordSelfFields(
        Expr.ObjectLiteral literal,
        JsonSerializationShape.Record shape,
        string fingerprint)
    {
        for (int index = 0; index < shape.Fields.Count; index++)
        {
            if (shape.Fields[index].Value is not JsonSerializationShape.Generic)
                continue;

            var key = (fingerprint, index);
            TypeInfo? valueType = _typeMap?.Get(literal.Properties[index].Value);
            if (JsonSerializationShapeAnalyzer.IsNullishOnly(valueType))
                continue;

            if (JsonSerializationShapeAnalyzer.TryGetRecordShape(
                    valueType, out var valueShape) &&
                JsonSerializationShapeAnalyzer.Fingerprint(valueShape) == fingerprint &&
                !_invalidCompactRecordSelfFields.Contains(key))
            {
                _set.CompactObjectRecordSelfFields.Add(key);
                continue;
            }

            // Every non-nullish initializer for a typed slot must agree. Once a
            // conflicting value is observed, later literals cannot re-enable it.
            _invalidCompactRecordSelfFields.Add(key);
            _set.CompactObjectRecordSelfFields.Remove(key);
        }
    }

    private void CollectClosedJsonRecordShapes(JsonSerializationShape shape)
    {
        switch (shape)
        {
            case JsonSerializationShape.Record record:
                string fingerprint = JsonSerializationShapeAnalyzer.Fingerprint(record);
                _set.JsonScalarRecordShapeFingerprints.Add(fingerprint);
                _set.JsonScalarRecordShapes.TryAdd(fingerprint, record);
                foreach (var (_, value) in record.Fields)
                    CollectClosedJsonRecordShapes(value);
                break;
            case JsonSerializationShape.Array array:
                CollectClosedJsonRecordShapes(array.Element);
                break;
        }
    }

    // A constructor used as a value may reach a write via an alias or callback
    // declared earlier in the program. Direct member reads and new Promise(...)
    // do not themselves expose the constructor.
    private void VisitConstructorReceiver(Expr receiver)
    {
        if (receiver is not Expr.Variable { Name.Lexeme: "Iterator" } &&
            !IsDateConstructor(receiver) && !IsPromiseConstructor(receiver) && !IsReflectObject(receiver))
        {
            VisitExpr(receiver);
            return;
        }
        _constructorReceiverReads++;
        try { VisitExpr(receiver); }
        finally { _constructorReceiverReads--; }
    }

    private bool IsDateConstructorEscape(Expr expr) => IsDateConstructor(expr) || expr switch
    {
        Expr.Get { Object: var owner, Name.Lexeme: "constructor" } =>
            IsDatePrototype(owner) || CouldTargetDateInstance(owner),
        Expr.GetIndex { Object: var owner, Index: Expr.Literal { Value: "constructor" } } =>
            IsDatePrototype(owner) || CouldTargetDateInstance(owner),
        _ => false
    };

    private bool IsDateConstructor(Expr expr) => expr switch
    {
        Expr.Variable variable => _dateConstructorAliases.Contains(variable.Name.Lexeme),
        Expr.Get { Object: var owner, Name.Lexeme: "Date" } => IsGlobalObject(owner),
        Expr.GetIndex { Object: var owner, Index: Expr.Literal { Value: "Date" } } =>
            IsGlobalObject(owner),
        Expr.Grouping grouping => IsDateConstructor(grouping.Expression),
        Expr.TypeAssertion assertion => IsDateConstructor(assertion.Expression),
        Expr.Satisfies satisfies => IsDateConstructor(satisfies.Expression),
        Expr.NonNullAssertion nonNull => IsDateConstructor(nonNull.Expression),
        _ => false
    };

    private bool IsDatePrototype(Expr expr) => expr switch
    {
        Expr.Variable variable => _datePrototypeAliases.Contains(variable.Name.Lexeme),
        Expr.Get { Name.Lexeme: "prototype" } get => IsDateConstructor(get.Object),
        Expr.GetIndex { Index: Expr.Literal { Value: "prototype" } } get =>
            IsDateConstructor(get.Object),
        Expr.Grouping grouping => IsDatePrototype(grouping.Expression),
        Expr.TypeAssertion assertion => IsDatePrototype(assertion.Expression),
        Expr.Satisfies satisfies => IsDatePrototype(satisfies.Expression),
        Expr.NonNullAssertion nonNull => IsDatePrototype(nonNull.Expression),
        _ => false
    };

    private bool CouldTargetDateInstance(Expr expr)
    {
        while (true)
        {
            switch (expr)
            {
                case Expr.Grouping grouping:
                    expr = grouping.Expression;
                    continue;
                case Expr.TypeAssertion assertion:
                    expr = assertion.Expression;
                    continue;
                case Expr.Satisfies satisfies:
                    expr = satisfies.Expression;
                    continue;
                case Expr.NonNullAssertion nonNull:
                    expr = nonNull.Expression;
                    continue;
            }

            break;
        }

        return (expr is Expr.Variable variable
                && _dateInstanceAliases.Contains(variable.Name.Lexeme))
            || _typeMap?.Get(expr) is TypeInfo.Date;
    }

    private void TrackDateAlias(string name, Expr initializer)
    {
        if (IsDateConstructor(initializer))
            _dateConstructorAliases.Add(name);
        if (IsDatePrototype(initializer))
            _datePrototypeAliases.Add(name);
        if (CouldTargetDateInstance(initializer))
            _dateInstanceAliases.Add(name);
    }

    private static bool IsDateInstanceMethodName(string name) => name is
        "getTime" or "getFullYear" or "getMonth" or "getDate" or "getDay" or
        "getHours" or "getMinutes" or "getSeconds" or "getMilliseconds" or
        "getTimezoneOffset" or "getUTCFullYear" or "getUTCMonth" or "getUTCDate" or
        "getUTCDay" or "getUTCHours" or "getUTCMinutes" or "getUTCSeconds" or
        "getUTCMilliseconds" or "getYear" or "setTime" or "setDate" or
        "setMilliseconds" or "setUTCDate" or "setUTCMilliseconds" or "setYear" or
        "setFullYear" or "setMonth" or "setHours" or "setMinutes" or "setSeconds" or
        "setUTCFullYear" or "setUTCMonth" or "setUTCHours" or "setUTCMinutes" or
        "setUTCSeconds" or "toISOString" or "toDateString" or "toTimeString" or
        "toUTCString" or "toLocaleDateString" or "toLocaleTimeString" or
        "toLocaleString" or "toJSON" or "valueOf" or "toString" or "__proto__";

    private bool IsGlobalObject(Expr expr) => expr switch
    {
        Expr.Variable variable => _globalObjectAliases.Contains(variable.Name.Lexeme),
        Expr.Grouping grouping => IsGlobalObject(grouping.Expression),
        Expr.TypeAssertion assertion => IsGlobalObject(assertion.Expression),
        Expr.Satisfies satisfies => IsGlobalObject(satisfies.Expression),
        Expr.NonNullAssertion nonNull => IsGlobalObject(nonNull.Expression),
        _ => false
    };

    private void TrackGlobalObjectAlias(string name, Expr initializer)
    {
        if (IsGlobalObject(initializer))
            _globalObjectAliases.Add(name);
    }

    private bool IsOpaqueEvaluator(Expr owner, string memberName) =>
        IsGlobalObject(owner) && memberName is "eval" or "Function";

    private void MarkProcessStreamRead(Expr receiver, string name)
    {
        if (name is not ("stdin" or "stdout" or "stderr")) return;
        if (ExpressionUnwrapper.Unwrap(receiver) switch
            {
                Expr.Variable { Name.Lexeme: "process" } => true,
                Expr.Get { Name.Lexeme: "process" } member => IsGlobalObject(member.Object),
                Expr.GetIndex { Index: Expr.Literal { Value: "process" } } member => IsGlobalObject(member.Object),
                _ => false,
            })
            _set.UsesNodeStreams = true;
    }

    private void MarkOpaqueEvaluatorMutation()
    {
        _set.UsesIteratorConstructorMutation = true;
        _set.UsesArrayBinding = true;
        _set.UsesWithEnvironment = true;
        _set.UsesArguments = true;
        _set.UsesArrayConstructorMutation = true;
        _set.UsesObjectIntegrityMutation = true;
        _set.UsesClassPrototypeMutation = true;
        _set.UsesDatePrototypeMutation = true;
        _set.UsesDateConstructorMutation = true;
        _set.UsesPromisePrototypeMutation = true;
        _set.UsesArrayPrototypeMutation = true;
        _set.UsesArrayReceiverScopes = true;
        _set.UsesNumberPrototypeMutation = true;
        _set.UsesNumberConstructorMutation = true;
        _set.UsesRegExpPrototypeMutation = true;
        _set.UsesStringPrototypeMutation = true;
        _set.UsesMathMutation = true;
        _set.UsesGlobalParseIntMutation = true;
    }

    private void MarkGlobalPropertyMutation(Expr owner, string propertyName)
    {
        if (!IsGlobalObject(owner))
            return;

        switch (propertyName)
        {
            case "Array":
                _set.UsesArrayConstructorMutation = true;
                break;
            case "Date":
                _set.UsesDatePrototypeMutation = true;
                _set.UsesDateConstructorMutation = true;
                break;
            case "Promise":
                _set.UsesPromisePrototypeMutation = true;
                break;
            case "Number":
                _set.UsesNumberPrototypeMutation = true;
                _set.UsesNumberConstructorMutation = true;
                break;
            case "RegExp":
                _set.UsesRegExpPrototypeMutation = true;
                break;
            case "String":
                _set.UsesStringPrototypeMutation = true;
                break;
            case "Math":
                _set.UsesMathMutation = true;
                break;
            case "parseInt":
                _set.UsesGlobalParseIntMutation = true;
                break;
        }
    }

    private bool IsNumberConstructor(Expr expr) => expr switch
    {
        Expr.Variable variable => _numberConstructorAliases.Contains(variable.Name.Lexeme),
        Expr.Get { Object: var owner, Name.Lexeme: "Number" } => IsGlobalObject(owner),
        Expr.GetIndex { Object: var owner, Index: Expr.Literal { Value: "Number" } } =>
            IsGlobalObject(owner),
        Expr.Grouping grouping => IsNumberConstructor(grouping.Expression),
        Expr.TypeAssertion assertion => IsNumberConstructor(assertion.Expression),
        _ => false
    };

    private bool IsNumberPrototype(Expr expr) => expr switch
    {
        Expr.Variable variable => _numberPrototypeAliases.Contains(variable.Name.Lexeme),
        Expr.Get { Name.Lexeme: "prototype" } get => IsNumberConstructor(get.Object),
        Expr.GetIndex { Index: Expr.Literal { Value: "prototype" } } get =>
            IsNumberConstructor(get.Object),
        Expr.Grouping grouping => IsNumberPrototype(grouping.Expression),
        Expr.TypeAssertion assertion => IsNumberPrototype(assertion.Expression),
        _ => false
    };

    private bool IsNumberMutationTarget(Expr expr) =>
        IsNumberConstructor(expr) || IsNumberPrototype(expr);

    private bool IsNumberConstructorMutationTarget(Expr owner, string propertyName) =>
        IsNumberConstructor(owner)
        || (IsGlobalObject(owner) && propertyName == "Number");

    private void TrackNumberAlias(string name, Expr initializer)
    {
        if (IsNumberConstructor(initializer))
            _numberConstructorAliases.Add(name);
        if (IsNumberPrototype(initializer))
            _numberPrototypeAliases.Add(name);
    }

    private bool IsStringConstructor(Expr expr) => expr switch
    {
        Expr.Variable variable => _stringConstructorAliases.Contains(variable.Name.Lexeme),
        Expr.Get { Object: var owner, Name.Lexeme: "String" } => IsGlobalObject(owner),
        Expr.GetIndex { Object: var owner, Index: Expr.Literal { Value: "String" } } =>
            IsGlobalObject(owner),
        Expr.Grouping grouping => IsStringConstructor(grouping.Expression),
        Expr.TypeAssertion assertion => IsStringConstructor(assertion.Expression),
        Expr.Satisfies satisfies => IsStringConstructor(satisfies.Expression),
        Expr.NonNullAssertion nonNull => IsStringConstructor(nonNull.Expression),
        _ => false
    };

    private bool IsStringPrototype(Expr expr) => expr switch
    {
        Expr.Variable variable => _stringPrototypeAliases.Contains(variable.Name.Lexeme),
        Expr.Get { Name.Lexeme: "prototype" } get => IsStringConstructor(get.Object),
        Expr.GetIndex { Index: Expr.Literal { Value: "prototype" } } get =>
            IsStringConstructor(get.Object),
        Expr.Grouping grouping => IsStringPrototype(grouping.Expression),
        Expr.TypeAssertion assertion => IsStringPrototype(assertion.Expression),
        Expr.Satisfies satisfies => IsStringPrototype(satisfies.Expression),
        Expr.NonNullAssertion nonNull => IsStringPrototype(nonNull.Expression),
        _ => false
    };

    private bool IsStringMutationTarget(Expr expr) =>
        IsStringConstructor(expr) || IsStringPrototype(expr);

    private void TrackStringAlias(string name, Expr initializer)
    {
        if (IsStringConstructor(initializer))
            _stringConstructorAliases.Add(name);
        if (IsStringPrototype(initializer))
            _stringPrototypeAliases.Add(name);
    }

    private void VisitArgument(Expr argument)
    {
        // A callee can replace min/max through a parameter whose name is
        // unrelated to any of the caller's tracked aliases (#4079).
        if (IsMathObject(argument))
            _set.UsesMathMutation = true;
        VisitExpr(argument);
    }

    private bool IsMathObject(Expr expr) => expr switch
    {
        Expr.Variable variable => _mathAliases.Contains(variable.Name.Lexeme),
        Expr.Get { Object: var owner, Name.Lexeme: "Math" } => IsGlobalObject(owner),
        Expr.GetIndex { Object: var owner, Index: Expr.Literal { Value: "Math" } } =>
            IsGlobalObject(owner),
        Expr.Grouping grouping => IsMathObject(grouping.Expression),
        Expr.TypeAssertion assertion => IsMathObject(assertion.Expression),
        Expr.Satisfies satisfies => IsMathObject(satisfies.Expression),
        Expr.NonNullAssertion nonNull => IsMathObject(nonNull.Expression),
        _ => false
    };

    private void TrackMathAlias(string name, Expr initializer)
    {
        if (IsMathObject(initializer))
            _mathAliases.Add(name);
    }

    private bool IsRegExpConstructor(Expr expr) => expr switch
    {
        Expr.Variable variable => _regExpConstructorAliases.Contains(variable.Name.Lexeme),
        Expr.Get { Object: var owner, Name.Lexeme: "RegExp" } => IsGlobalObject(owner),
        Expr.GetIndex { Object: var owner, Index: Expr.Literal { Value: "RegExp" } } =>
            IsGlobalObject(owner),
        Expr.Grouping grouping => IsRegExpConstructor(grouping.Expression),
        Expr.TypeAssertion assertion => IsRegExpConstructor(assertion.Expression),
        Expr.Satisfies satisfies => IsRegExpConstructor(satisfies.Expression),
        Expr.NonNullAssertion nonNull => IsRegExpConstructor(nonNull.Expression),
        _ => false
    };

    private bool IsRegExpPrototype(Expr expr) => expr switch
    {
        Expr.Variable variable => _regExpPrototypeAliases.Contains(variable.Name.Lexeme),
        Expr.Get { Name.Lexeme: "prototype" } get => IsRegExpConstructor(get.Object),
        Expr.GetIndex { Index: Expr.Literal { Value: "prototype" } } get =>
            IsRegExpConstructor(get.Object),
        Expr.Grouping grouping => IsRegExpPrototype(grouping.Expression),
        Expr.TypeAssertion assertion => IsRegExpPrototype(assertion.Expression),
        Expr.Satisfies satisfies => IsRegExpPrototype(satisfies.Expression),
        Expr.NonNullAssertion nonNull => IsRegExpPrototype(nonNull.Expression),
        _ => false
    };

    private bool IsRegExpMutationTarget(Expr expr) =>
        IsRegExpConstructor(expr) || IsRegExpPrototype(expr);

    private void TrackRegExpAlias(string name, Expr initializer)
    {
        if (IsRegExpConstructor(initializer))
            _regExpConstructorAliases.Add(name);
        if (IsRegExpPrototype(initializer))
            _regExpPrototypeAliases.Add(name);
    }

    private void TrackIndexedMemberWrite(Expr receiver, Expr index)
    {
        if (index is Expr.Literal { Value: string name })
        {
            _set.AssignedMemberNames.Add(name);
            MarkGlobalPropertyMutation(receiver, name);
        }
        else if (index is not Expr.Literal &&
            _typeMap?.Get(receiver) is not (TypeInfo.Array or TypeInfo.Tuple or TypeInfo.TypedArray))
            _set.UsesComputedClassMemberWrites = true;
    }

    private bool CouldTargetClassMethod(Expr receiver, string methodName) =>
        _typeMap?.Get(receiver) is TypeInfo.Instance instance
        && instance.ResolvedClassType switch
        {
            TypeInfo.Class c => c.Methods.ContainsKey(methodName),
            TypeInfo.MutableClass c => c.Methods.ContainsKey(methodName),
            _ => false
        };

    private bool IsClassInstance(Expr receiver) =>
        _typeMap?.Get(receiver) is TypeInfo.Instance;

    private bool IsGlobalBuiltin(Expr expr, string name) => ExpressionUnwrapper.Unwrap(expr) switch
    {
        Expr.Variable variable => variable.Name.Lexeme == name,
        Expr.Get member => member.Name.Lexeme == name && IsGlobalObject(member.Object),
        Expr.GetIndex member => IsGlobalObject(member.Object)
            && GlobalEvaluatorProvenanceAnalysis.CouldBePropertyKey(member.Index, _typeMap, name),
        _ => false
    };

    private bool IsReflectObject(Expr expr) => IsGlobalBuiltin(expr, "Reflect");
    private bool IsPromiseConstructor(Expr expr) => IsGlobalBuiltin(expr, "Promise");

    // A Promise can expose the intrinsic constructor through its inherited
    // property, even when the instance has been widened to any. Once the
    // constructor escapes, a callback or alias can replace its static methods.
    // Reflect.get and descriptors of the prototype or global object can
    // expose the same constructor. Check method reads as well as calls.
    private bool IsPromiseConstructorEscape(Expr expr) => IsPromiseConstructor(expr) || IsReflectObject(expr) || expr switch
    {
        Expr.Get { Name.Lexeme: "get" } member => IsReflectObject(member.Object),
        Expr.Get { Name.Lexeme: "getOwnPropertyDescriptor" or "getOwnPropertyDescriptors" } => true,
        Expr.Get { Name.Lexeme: "constructor" } member => CouldTargetPromiseInstance(member.Object),
        Expr.GetIndex index => CouldReadPromiseConstructor(index),
        _ => false
    };

    private bool CouldReadPromiseConstructor(Expr.GetIndex index)
    {
        bool CouldRead(string key) =>
            GlobalEvaluatorProvenanceAnalysis.CouldBePropertyKey(index.Index, _typeMap, key);
        bool reflect = IsReflectObject(index.Object);
        return (reflect && CouldRead("get"))
            || ((reflect || IsGlobalBuiltin(index.Object, "Object"))
                && (CouldRead("getOwnPropertyDescriptor") || CouldRead("getOwnPropertyDescriptors")))
            || (CouldTargetPromiseInstance(index.Object) && CouldRead("constructor"));
    }

    private bool CouldTargetPromiseInstance(Expr expr)
    {
        expr = ExpressionUnwrapper.Unwrap(expr);
        // The built-in process is installed directly in the type environment
        // without a source binding. Its env accessor always returns a dictionary.
        // A shadow can have a symbol but no declaration spans when the checker
        // runs without a SourceDocument, so only exempt an unbound reference.
        if (expr is Expr.Get { Object: Expr.Variable { Name.Lexeme: "process" } process, Name.Lexeme: "env" }
            && _typeMap is not null && _typeMap.GetValueBinding(process.Name) is null)
            return false;
        return _typeMap?.Get(expr) is null or TypeInfo.Promise or TypeInfo.Any or TypeInfo.Unknown
            or TypeInfo.Object or TypeInfo.TypeParameter or TypeInfo.Union or TypeInfo.Intersection;
    }

    private bool IsPromisePrototype(Expr expr) => expr switch
    {
        Expr.Get { Name.Lexeme: "prototype" } member => IsPromiseConstructor(member.Object),
        Expr.GetIndex { Index: Expr.Literal { Value: "prototype" } } member => IsPromiseConstructor(member.Object),
        _ => false
    };

    private bool IsPromiseMutationTarget(Expr expr)
    {
        while (true)
        {
            switch (expr)
            {
                case Expr.Grouping grouping:
                    expr = grouping.Expression;
                    continue;
                case Expr.TypeAssertion assertion:
                    expr = assertion.Expression;
                    continue;
                case Expr.Satisfies satisfies:
                    expr = satisfies.Expression;
                    continue;
                case Expr.NonNullAssertion nonNull:
                    expr = nonNull.Expression;
                    continue;
            }
            break;
        }

        return IsPromiseConstructor(expr)
            || IsPromisePrototype(expr)
            || _typeMap?.Get(expr) is TypeInfo.Promise;
    }

    private void TrackArrayAliases(string name, Expr initializer)
    {
        if (IsArrayConstructor(initializer))
            _arrayConstructorAliases.Add(name);
        if (IsSymbolIterator(initializer))
            _iteratorSymbolAliases.Add(name);
    }

    private bool IsArrayConstructor(Expr expr) => ExpressionUnwrapper.Unwrap(expr) switch
    {
        Expr.Variable variable => _arrayConstructorAliases.Contains(variable.Name.Lexeme),
        Expr.Get { Name.Lexeme: "Array" } get => IsGlobalObject(get.Object),
        Expr.GetIndex { Index: Expr.Literal { Value: "Array" } } get => IsGlobalObject(get.Object),
        _ => false
    };

    private bool IsArrayPrototype(Expr expr) => ExpressionUnwrapper.Unwrap(expr) switch
    {
        Expr.Get { Name.Lexeme: "prototype" } get => IsArrayConstructor(get.Object),
        // An opaque key on the constructor can export Array.prototype. Once
        // exported, a later alias write can replace push before a private loop.
        Expr.GetIndex { Index: Expr.Literal { Value: "prototype" } or not Expr.Literal } get =>
            IsArrayConstructor(get.Object),
        _ => false
    };

    private bool IsSymbolIterator(Expr expr)
    {
        if (_typeMap?.Get(expr) is TypeInfo.UniqueSymbol { DeclarationId: "Symbol.iterator" })
            return true;
        return expr switch
        {
            Expr.Variable variable => _iteratorSymbolAliases.Contains(variable.Name.Lexeme),
            Expr.GetIndex { Object: Expr.Variable { Name.Lexeme: "Symbol" }, Index: Expr.Literal { Value: "iterator" } } => true,
            Expr.Get
            {
                Object: Expr.Variable { Name.Lexeme: "Symbol" },
                Name.Lexeme: "iterator"
            } => true,
            Expr.Grouping grouping => IsSymbolIterator(grouping.Expression),
            Expr.TypeAssertion assertion => IsSymbolIterator(assertion.Expression),
            Expr.Satisfies satisfies => IsSymbolIterator(satisfies.Expression),
            Expr.NonNullAssertion nonNull => IsSymbolIterator(nonNull.Expression),
            _ => false
        };
    }

    private static bool IsArrayMutatorName(string name) =>
        name is "push" or "shift" or "unshift";

    // An alias or parameter can hide an own push, shift, unshift or iterator
    // override. Numeric indices (including items[items.length]) and known
    // unrelated string keys leave the built-in methods available.
    private bool CouldWriteArrayMethod(Expr receiver, Expr key)
    {
        if (!CouldTargetArray(receiver)) return false;
        key = ExpressionUnwrapper.Unwrap(key);
        if (key is Expr.Literal literal)
            return literal.Value is string name && IsArrayMutatorName(name);
        if (_typeMap?.Get(key) is TypeInfo.NumberLiteral or TypeInfo.Primitive { Type: TokenType.TYPE_NUMBER })
            return false;
        if (IsSymbolIterator(key)) return true;
        return GlobalEvaluatorProvenanceAnalysis.CouldBePropertyKey(key, _typeMap, "push")
            || GlobalEvaluatorProvenanceAnalysis.CouldBePropertyKey(key, _typeMap, "shift")
            || GlobalEvaluatorProvenanceAnalysis.CouldBePropertyKey(key, _typeMap, "unshift");
    }

    private void TrackPlainParameters(List<Stmt.Parameter> parameters)
    {
        // A destructuring initializer can run a nested function before a
        // later parameter is initialized, even without a top-level default.
        if (_typeMap == null || parameters.Any(p => p.DefaultValue != null || p.HasBindingExpressions)) return;
        foreach (var p in parameters)
            if (_typeMap.GetValueBinding(p.Name) is { } binding)
                _plainParameters.Add(binding);
    }

    private void VisitStatementList(List<Stmt> statements)
    {
        for (int i = 0; i < statements.Count; i++)
        {
            VisitStmt(statements[i]);
            // Only a constant receiver and an initialized parameter read can
            // separate the store from this reset. In particular, never move
            // a computed key call or a potentially throwing lexical read.
            if (i == 0 || _typeMap == null ||
                statements[i] is not Stmt.Expression { Expr: Expr.SetIndex
                    { Object: Expr.Variable target, Index: Expr.Variable key, Value: Expr.Literal { Value: 0d } } reset } ||
                statements[i - 1] is not Stmt.Expression { Expr: Expr.SetIndex { Object: Expr.Variable source } write } ||
                !IsComputedPromiseReset(reset, _typeMap) ||
                _typeMap.GetValueBinding(target.Name) is not { } receiver || !_constantArrayViews.Contains(receiver) ||
                _typeMap.GetValueBinding(source.Name) != receiver ||
                _typeMap.GetValueBinding(key.Name) is not { } parameter || !_plainParameters.Contains(parameter))
                continue;
            _set.ImmediateArrayResetKeys[write] = key;
        }
    }

    // Keep reset recognition and guarded push invalidation in sync. Type
    // assertions disappear at runtime, including (log as any)[key] = size.
    internal static bool IsComputedPromiseReset(Expr.SetIndex write, TypeMap? types)
    {
        if (types == null || write.Index is Expr.Literal ||
            types.Get(write.Index) is TypeInfo.NumberLiteral or TypeInfo.Primitive { Type: TokenType.TYPE_NUMBER }
                or TypeInfo.Symbol or TypeInfo.UniqueSymbol)
            return false;

        var target = ExpressionUnwrapper.Unwrap(write.Object);
        if (target is Expr.Super or Expr.Variable { Name.Lexeme: "globalThis" } ||
            !IsArrayView(types.Get(write.Object)) && !IsArrayView(types.Get(target)))
            return false;

        return write.Value is Expr.Literal literal
            ? literal.Value is 0d
            : CouldBeZero(types.Get(write.Value));

        static bool CouldBeZero(TypeInfo? type) => type switch
        {
            TypeInfo.NumberLiteral or TypeInfo.Primitive { Type: TokenType.TYPE_NUMBER } or TypeInfo.Any => true,
            TypeInfo.Union union => union.Types.Any(CouldBeZero),
            TypeInfo.TypeParameter parameter => CouldBeZero(parameter.Constraint),
            _ => false
        };
    }

    // A structural view exposing only length still aliases the whole array.
    // Its computed key can replace push even when the annotation says "length".
    // This is only a candidate filter. Direct operations guard the actual array.
    internal static bool IsArrayView(TypeInfo? type) => type switch
    {
        TypeInfo.Array or TypeInfo.Tuple or TypeInfo.Any or TypeInfo.Unknown or TypeInfo.Object => true,
        TypeInfo.Record record => record.Fields.ContainsKey("length") || record.Fields.Keys.Any(IsArrayMutatorName),
        TypeInfo.Interface itf => itf.GetAllMembers().Any(m => m.Key == "length" || IsArrayMutatorName(m.Key)),
        TypeInfo.TypeParameter parameter => parameter.Constraint == null || IsArrayView(parameter.Constraint),
        TypeInfo.Intersection intersection => intersection.Types.Any(IsArrayView),
        TypeInfo.Union union => union.Types.Any(IsArrayView),
        _ => false
    };

    private bool CouldTargetArray(Expr expr)
    {
        // Preserve the useful static type through casts commonly used to mutate a
        // builtin method (`(items as any).push = ...`).  If type information is not
        // available, be conservative: the feature set is also used by callers that
        // construct a detector without a TypeMap.
        while (true)
        {
            // An object alias can be asserted back to an array. Keep the
            // evidence from either side of a cast when checking method writes.
            if (_typeMap?.Get(expr) is { } type && IsArrayView(type)) return true;
            switch (expr)
            {
                case Expr.Grouping grouping:
                    expr = grouping.Expression;
                    continue;
                case Expr.TypeAssertion assertion:
                    expr = assertion.Expression;
                    continue;
                case Expr.Satisfies satisfies:
                    expr = satisfies.Expression;
                    continue;
                case Expr.NonNullAssertion nonNull:
                    expr = nonNull.Expression;
                    continue;
            }

            break;
        }

        return _typeMap?.Get(expr) is null;
    }

    private void MarkStableDiscardedArrayPushLiteral(Expr expression)
    {
        if (_typeMap is null || expression is not Expr.Call
            {
                Optional: false,
                Callee: Expr.Get
                {
                    Optional: false,
                    Object: { } receiver,
                    Name.Lexeme: "push"
                },
                Arguments: [Expr.ObjectLiteral literal]
            } || _typeMap.Get(receiver) is not TypeInfo.Array)
            return;

        _set.CompactObjectRecordStablePushLiterals.Add(literal);
    }

    private void MarkMutationOperand(Expr operand)
    {
        if (operand is Expr.Get property)
        {
            MarkMutationTarget(property.Object);
            MarkGlobalPropertyMutation(property.Object, property.Name.Lexeme);
            if (IsArrayMutatorName(property.Name.Lexeme) && CouldTargetArray(property.Object))
                _set.UsesArrayPrototypeMutation = true;
            if (IsDatePrototype(property.Object)
                || (IsDateInstanceMethodName(property.Name.Lexeme)
                    && CouldTargetDateInstance(property.Object))
                || (property.Name.Lexeme == "prototype"
                    && IsDateConstructor(property.Object)))
            {
                _set.UsesDatePrototypeMutation = true;
            }
            if (IsNumberMutationTarget(property.Object)
                || (IsGlobalObject(property.Object)
                    && property.Name.Lexeme == "Number"))
            {
                _set.UsesNumberPrototypeMutation = true;
            }
            if (IsNumberConstructorMutationTarget(
                    property.Object, property.Name.Lexeme))
                _set.UsesNumberConstructorMutation = true;
        }
        else if (operand is Expr.GetIndex index)
        {
            MarkMutationTarget(index.Object);
            if (CouldWriteArrayMethod(index.Object, index.Index))
                _set.UsesArrayPrototypeMutation = true;
            if (index.Index is Expr.Literal { Value: string incrementMember })
                MarkGlobalPropertyMutation(index.Object, incrementMember);
            if (IsDatePrototype(index.Object)
                || (CouldTargetDateInstance(index.Object)
                    && (index.Index is not Expr.Literal { Value: string dateIncrementMember }
                        || IsDateInstanceMethodName(dateIncrementMember))))
            {
                _set.UsesDatePrototypeMutation = true;
            }
            if (IsNumberMutationTarget(index.Object)
                || (IsGlobalObject(index.Object)
                    && index.Index is Expr.Literal { Value: "Number" }))
            {
                _set.UsesNumberPrototypeMutation = true;
            }
            if (index.Index is Expr.Literal { Value: string incrementNumberProperty }
                && IsNumberConstructorMutationTarget(
                    index.Object, incrementNumberProperty))
                _set.UsesNumberConstructorMutation = true;
        }
    }

    private void CollectStableSourceFunctionNames(IReadOnlyList<Stmt> statements)
    {
        var stableFunctions = new HashSet<Stmt.Function>();
        StableFunctionBindingAnalyzer.Analyze(statements, stableFunctions);

        // A simple-name call is safe to treat as a call into scanned source only when
        // the declaration is the sole binding with that name anywhere in the tree.
        // This deliberately rejects otherwise harmless shadows; accepting one could
        // let a record escape through a parameter/import/local that happens to share a
        // source function's spelling.
        var declarations = new DeclaredNameCounter();
        foreach (var statement in statements)
            declarations.Visit(statement);
        _opaqueValueBindings.UnionWith(declarations.OpaqueValueBindings);

        foreach (var function in stableFunctions)
        {
            TypeInfo.Function? functionType = _typeMap?.GetFunctionType(function.Name.Lexeme);
            bool hasOpaqueBoundary = functionType is not null &&
                (ContainsOpaqueType(functionType.ReturnType) ||
                 functionType.ParamTypes.Any(ContainsOpaqueType));
            if (!hasOpaqueBoundary &&
                declarations.Counts.GetValueOrDefault(function.Name.Lexeme) == 1)
                _sourceFunctions.Add(function.Name.Lexeme);
        }
    }

    private void CollectCanonicalCompactRecordShapes(IReadOnlyList<Stmt> statements)
    {
        if (_typeMap is null)
            return;
        foreach (var statement in statements)
            Collect(statement);

        void Collect(Stmt statement)
        {
            switch (statement)
            {
                case Stmt.Function function:
                    if (_typeMap.GetFunctionType(function.Name.Lexeme) is { } functionType)
                    {
                        Add(functionType.ReturnType);
                        foreach (var parameterType in functionType.ParamTypes)
                            Add(parameterType);
                    }
                    break;
                case Stmt.Export { Declaration: { } declaration }:
                    Collect(declaration);
                    break;
                case Stmt.Sequence sequence:
                    foreach (var inner in sequence.Statements)
                        Collect(inner);
                    break;
            }
        }

        void Add(TypeInfo type)
        {
            if (!JsonSerializationShapeAnalyzer.TryGetRecordShape(type, out var shape) ||
                shape.Fields.Count is < 1 or > 4 ||
                !shape.Fields.Any(field => field.Value is JsonSerializationShape.Generic))
                return;
            _canonicalCompactRecordShapes.TryAdd(
                JsonSerializationShapeAnalyzer.Fingerprint(shape), shape);
        }
    }

    private sealed class DeclaredNameCounter : AstVisitorBase
    {
        public Dictionary<string, int> Counts { get; } = [];
        public HashSet<string> OpaqueValueBindings { get; } = new(StringComparer.Ordinal);

        private void Add(string name) =>
            Counts[name] = Counts.GetValueOrDefault(name) + 1;

        private void AddParameters(IEnumerable<Stmt.Parameter> parameters)
        {
            foreach (var parameter in parameters)
            {
                Add(parameter.Name.Lexeme);
                if (IsOpaqueAnnotation(parameter.Type))
                    OpaqueValueBindings.Add(parameter.Name.Lexeme);
            }
        }

        private static bool IsOpaqueAnnotation(string? annotation) =>
            annotation?.Trim() is "any" or "unknown";

        protected override void VisitVar(Stmt.Var stmt)
        {
            Add(stmt.Name.Lexeme);
            if (IsOpaqueAnnotation(stmt.TypeAnnotation))
                OpaqueValueBindings.Add(stmt.Name.Lexeme);
            base.VisitVar(stmt);
        }

        protected override void VisitConst(Stmt.Const stmt)
        {
            Add(stmt.Name.Lexeme);
            if (IsOpaqueAnnotation(stmt.TypeAnnotation))
                OpaqueValueBindings.Add(stmt.Name.Lexeme);
            base.VisitConst(stmt);
        }

        protected override void VisitFunction(Stmt.Function stmt)
        {
            Add(stmt.Name.Lexeme);
            AddParameters(stmt.Parameters);
            base.VisitFunction(stmt);
        }

        protected override void VisitArrowFunction(Expr.ArrowFunction expr)
        {
            if (expr.Name is not null)
                Add(expr.Name.Lexeme);
            AddParameters(expr.Parameters);
            base.VisitArrowFunction(expr);
        }

        protected override void VisitClass(Stmt.Class stmt)
        {
            Add(stmt.Name.Lexeme);
            base.VisitClass(stmt);
            if (stmt.StaticInitializers is not null)
                foreach (var block in stmt.StaticInitializers.OfType<Stmt.StaticBlock>())
                    Visit(block);
        }

        protected override void VisitClassExpr(Expr.ClassExpr expr)
        {
            if (expr.Name is not null)
                Add(expr.Name.Lexeme);
            base.VisitClassExpr(expr);
            if (expr.StaticInitializers is not null)
                foreach (var block in expr.StaticInitializers.OfType<Stmt.StaticBlock>())
                    Visit(block);
        }

        protected override void VisitEnum(Stmt.Enum stmt)
        {
            Add(stmt.Name.Lexeme);
            base.VisitEnum(stmt);
        }

        protected override void VisitNamespace(Stmt.Namespace stmt)
        {
            Add(stmt.Name.Lexeme);
            base.VisitNamespace(stmt);
        }

        protected override void VisitForOf(Stmt.ForOf stmt)
        {
            Add(stmt.Variable.Lexeme);
            base.VisitForOf(stmt);
        }

        protected override void VisitForIn(Stmt.ForIn stmt)
        {
            Add(stmt.Variable.Lexeme);
            base.VisitForIn(stmt);
        }

        protected override void VisitTryCatch(Stmt.TryCatch stmt)
        {
            if (stmt.CatchParam is not null)
                Add(stmt.CatchParam.Lexeme);
            base.VisitTryCatch(stmt);
        }

        protected override void VisitImport(Stmt.Import stmt)
        {
            if (stmt.DefaultImport is not null)
                Add(stmt.DefaultImport.Lexeme);
            if (stmt.NamespaceImport is not null)
                Add(stmt.NamespaceImport.Lexeme);
            if (stmt.NamedImports is not null)
            {
                foreach (var specifier in stmt.NamedImports)
                {
                    if (!specifier.IsTypeOnly)
                        Add((specifier.LocalName ?? specifier.Imported).Lexeme);
                }
            }
            base.VisitImport(stmt);
        }

        protected override void VisitImportAlias(Stmt.ImportAlias stmt)
        {
            Add(stmt.AliasName.Lexeme);
            base.VisitImportAlias(stmt);
        }

        protected override void VisitImportRequire(Stmt.ImportRequire stmt)
        {
            Add(stmt.AliasName.Lexeme);
            base.VisitImportRequire(stmt);
        }
    }

    private void MarkMutationTarget(Expr target)
    {
        if (target is Expr.Variable { Name.Lexeme: "Iterator" })
            _set.UsesIteratorConstructorMutation = true;
        if (IsDateConstructor(target))
            _set.UsesDateConstructorMutation = true;
        if (IsStringMutationTarget(target))
            _set.UsesStringPrototypeMutation = true;
        if (IsMathObject(target))
            _set.UsesMathMutation = true;
        MarkObjectLiteralShape(target);
        TypeInfo? type = _typeMap?.Get(target);
        if (type is TypeInfo.Any or TypeInfo.Unknown)
            _set.PotentiallyMaterializesUnknownCompactObjectRecordShape = true;
        else if (type is TypeInfo.Instance)
            // A class-view property write materializes its outer carrier. Its
            // unsubstituted field parameters do not identify mutated child values.
            RecordStructuralMaterializationView(type);
        else
            MarkPotentiallyMaterialized(type);
    }

    private void MarkPotentiallyMaterialized(Expr expression)
    {
        MarkObjectLiteralShape(expression);
        MarkPotentiallyMaterialized(_typeMap?.Get(expression));
        // Contextual annotations can erase a nested argument's actual shape. Its
        // checked child expressions still identify carriers crossing this boundary.
        switch (expression)
        {
            case Expr.ObjectLiteral literal:
                foreach (var property in literal.Properties) MarkPotentiallyMaterialized(property.Value);
                break;
            case Expr.ArrayLiteral array:
                foreach (var element in array.Elements) MarkPotentiallyMaterialized(element);
                break;
            case Expr.Grouping grouping: MarkPotentiallyMaterialized(grouping.Expression); break;
            case Expr.TypeAssertion assertion: MarkPotentiallyMaterialized(assertion.Expression); break;
            case Expr.Satisfies satisfies: MarkPotentiallyMaterialized(satisfies.Expression); break;
            case Expr.NonNullAssertion assertion: MarkPotentiallyMaterialized(assertion.Expression); break;
            case Expr.Spread spread: MarkPotentiallyMaterialized(spread.Expression); break;
        }
    }

    private void MarkObjectLiteralShape(Expr expression)
    {
        Expr unwrapped = expression switch
        {
            Expr.Grouping grouping => grouping.Expression,
            Expr.TypeAssertion assertion => assertion.Expression,
            Expr.Satisfies satisfies => satisfies.Expression,
            Expr.NonNullAssertion assertion => assertion.Expression,
            _ => expression
        };
        if (!ReferenceEquals(unwrapped, expression))
        {
            MarkObjectLiteralShape(unwrapped);
            return;
        }

        if (expression is Expr.ObjectLiteral literal &&
            JsonSerializationShapeAnalyzer.TryAnalyzeCompactObjectLiteral(
                literal, _typeMap, _canonicalCompactRecordShapes.Values,
                out var shape))
        {
            _set.PotentiallyMaterializedCompactObjectRecordShapes.Add(
                JsonSerializationShapeAnalyzer.Fingerprint(shape));
        }
    }

    private void MarkPotentiallyMaterialized(TypeInfo? type)
    {
        var visited = new HashSet<TypeInfo>(ReferenceEqualityComparer.Instance);
        MarkPotentiallyMaterialized(type, visited);
    }

    private void MarkPotentiallyMaterialized(TypeInfo? type, HashSet<TypeInfo> visited)
    {
        if (type is null || !visited.Add(type))
            return;

        switch (type)
        {
            case TypeInfo.Instance instance:
                RecordStructuralMaterializationView(instance);
                switch (instance.ResolvedClassType)
                {
                    case TypeInfo.Class cls:
                        foreach (var member in cls.FieldTypes.Values.Concat(cls.Getters.Values).Concat(cls.Setters.Values))
                            MarkPotentiallyMaterialized(member, visited);
                        if (cls.Superclass is not null)
                            MarkPotentiallyMaterialized(new TypeInfo.Instance(cls.Superclass), visited);
                        break;
                    case TypeInfo.MutableClass cls:
                        foreach (var member in cls.FieldTypes.Values.Concat(cls.Getters.Values).Concat(cls.Setters.Values))
                            MarkPotentiallyMaterialized(member, visited);
                        if (cls.Superclass is not null)
                            MarkPotentiallyMaterialized(new TypeInfo.Instance(cls.Superclass), visited);
                        break;
                }
                break;
            case TypeInfo.Record record:
                RecordStructuralMaterializationView(record);
                if (JsonSerializationShapeAnalyzer.TryAnalyze(record, out var analyzed) &&
                    analyzed is JsonSerializationShape.Record shape &&
                    shape.Fields.Count is >= 1 and <= 4)
                {
                    _set.PotentiallyMaterializedCompactObjectRecordShapes.Add(
                        JsonSerializationShapeAnalyzer.Fingerprint(shape));
                }
                foreach (var fieldType in record.Fields.Values)
                    MarkPotentiallyMaterialized(fieldType, visited);
                if (record.StringIndexType is not null)
                    MarkPotentiallyMaterialized(record.StringIndexType, visited);
                if (record.NumberIndexType is not null)
                    MarkPotentiallyMaterialized(record.NumberIndexType, visited);
                if (record.SymbolIndexType is not null)
                    MarkPotentiallyMaterialized(record.SymbolIndexType, visited);
                break;
            case TypeInfo.InstantiatedGeneric { GenericDefinition: TypeInfo.GenericInterface } instantiated:
                if (TryProjectMaterializationInterface(instantiated, out var projected))
                    MarkPotentiallyMaterialized(projected, visited);
                else
                    _set.PotentiallyMaterializesUnknownCompactObjectRecordShape = true;
                break;
            case TypeInfo.Interface itf:
                RecordStructuralMaterializationView(itf);
                foreach (var member in itf.Members.Values)
                    MarkPotentiallyMaterialized(member, visited);
                if (itf.Extends is not null)
                    foreach (var parent in itf.Extends)
                        MarkPotentiallyMaterialized(parent, visited);
                break;
            case TypeInfo.Intersection intersection:
                RecordStructuralMaterializationView(intersection);
                foreach (var part in intersection.FlattenedTypes)
                    if (part is not TypeInfo.TypeParameter { Constraint: null })
                        MarkPotentiallyMaterialized(part, visited);
                break;
            case TypeInfo.TypeParameter parameter:
                if (parameter.Constraint is not null)
                    MarkPotentiallyMaterialized(parameter.Constraint, visited);
                else
                    _set.PotentiallyMaterializesUnknownCompactObjectRecordShape = true;
                break;
            case TypeInfo.Object:
                _set.PotentiallyMaterializesUnknownCompactObjectRecordShape = true;
                break;
            case TypeInfo.Union union:
                foreach (var member in union.Types)
                    MarkPotentiallyMaterialized(member, visited);
                break;
            case TypeInfo.Array array:
                MarkPotentiallyMaterialized(array.ElementType, visited);
                break;
            case TypeInfo.Tuple tuple:
                foreach (var element in tuple.Elements)
                    MarkPotentiallyMaterialized(element.Type, visited);
                if (tuple.RestElementType is not null)
                    MarkPotentiallyMaterialized(tuple.RestElementType, visited);
                break;
        }
    }
}
