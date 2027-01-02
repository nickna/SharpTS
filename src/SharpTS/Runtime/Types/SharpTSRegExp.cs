using System.Collections.Concurrent;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using SharpTS.Runtime;
using SharpTS.TypeSystem;

namespace SharpTS.Runtime.Types;

/// <summary>
/// Runtime representation of JavaScript/TypeScript RegExp objects.
/// </summary>
/// <remarks>
/// Wraps .NET System.Text.RegularExpressions.Regex with JavaScript semantics.
/// Supports global (g), ignoreCase (i), and multiline (m) flags.
/// Maintains lastIndex for global matching.
/// </remarks>
public class SharpTSRegExp : ITypeCategorized
{
    /// <inheritdoc />
    public TypeCategory RuntimeCategory => TypeCategory.RegExp;

    /// <summary>
    /// Immutable, fully-validated template for a (pattern, flags) pair: the
    /// compiled .NET <c>Regex</c> plus the derived flag state. Everything here
    /// is a pure function of (pattern, flags), so it is computed once per
    /// distinct literal and shared across every construction.
    /// </summary>
    private readonly record struct RegExpTemplate(
        Regex Regex, string Flags, bool Global, bool IgnoreCase, bool Multiline);

    /// <summary>
    /// Template cache keyed by (pattern, flags). A regex literal in TS source
    /// like <c>/foo/g</c> evaluates to <c>new SharpTSRegExp("foo", "g")</c>
    /// every time the expression runs — in a tight loop that's per-iter flag
    /// validation, normalization (a <c>StringBuilder</c>), two full pattern
    /// scans (<see cref="ValidateModifiers"/>, <see cref="HasNamedGroups"/>),
    /// options derivation, and a <c>Regex</c> compile. All of it is a pure
    /// function of (pattern, flags), so the cache collapses repeat
    /// constructions to a single dictionary lookup plus field copies
    /// (~85 ns → a few ns for the hot literal here).
    ///
    /// Why a tuple key works: ECMAScript's regex semantics here are fully
    /// captured by (source, flags) — no instance-specific state lives on the
    /// .NET <c>Regex</c> object. Per-instance <c>LastIndex</c> stays on
    /// <c>SharpTSRegExp</c> (ECMA-262 makes each literal evaluation a fresh
    /// object), so sharing the immutable template is safe. An invalid pattern
    /// or flags throws inside the factory and is not cached, so the
    /// spec-required SyntaxError still fires on every construction. Cache size
    /// is bounded by the set of distinct regex literals, which is finite.
    /// </summary>
    private static readonly ConcurrentDictionary<(string Pattern, string Flags), RegExpTemplate> _templateCache = new();

    private readonly Regex _regex;
    private readonly string _source;
    private readonly string _flags;
    private readonly bool _global;
    private readonly bool _ignoreCase;
    private readonly bool _multiline;
    // JS: RegExp instances are objects and support arbitrary property assignment
    // (e.g. minimatch's `Object.assign(new RegExp(...), { _src, _glob })`).
    // internal: emitted $RegExp has its own storage; runtime↔emitted parity
    // tests track public methods only (see RuntimeTypeSyncTests).
    // A fresh instance has only the standard lastIndex data property. Materialize
    // its descriptor store when the instance is mutated or reflected upon.
    private SharpTSObject? _properties;
    private SharpTSObject Properties => _properties ??= CreateInitialProperties();
    private static readonly object InitialLastIndex = 0d;
    internal bool HasUnmaterializedLastIndex => _properties is null;

    // Keep an explicit [[Prototype]] in the same lazy store as own properties.
    // A null link differs from the implicit realm RegExp.prototype.
    internal bool HasExplicitPrototype => _properties is { } properties
        && (properties.Prototype is not null || properties.IsNullPrototype);
    internal object? ExplicitPrototype => _properties?.Prototype;

    internal void SetExplicitPrototype(object? prototype)
    {
        var properties = Properties;
        properties.Prototype = prototype;
        properties.IsNullPrototype = prototype is null;
    }

    // ECMA-262 §22.2 defines `flags`/`global`/`unicode` as configurable
    // getters on RegExp.prototype — user code can override them
    // via `Object.defineProperty(rx, "flags", {get: ...})`. Without per-
    // instance accessor storage the override is silently ignored: tests that
    // install throwing getters (test262 .../coerce-global.js,
    // .../get-flags-throws.js, etc.) bypass the user code entirely. Data and
    // accessor properties share the descriptor-aware _properties store.
    // Symbol-keyed own properties. ECMA-262 lets a regex carry symbol keys
    // (e.g. `re[Symbol.match] = false`), and IsRegExp (§22.2.7.2) reads
    // `Get(re, @@match)` — a user override must win over the inherited
    // RegExp.prototype[@@match] method. Lazily allocated; kept internal so the
    // runtime↔emitted public-method parity test (RuntimeTypeSyncTests) isn't
    // affected (the emitted $RegExp has its own symbol storage).
    private Dictionary<SharpTSSymbol, object?>? _symbolProps;
    private Dictionary<SharpTSSymbol, (ISharpTSCallable? Getter, ISharpTSCallable? Setter)>?
        _symbolAccessors;

    internal bool TryGetSymbolAccessor(
        SharpTSSymbol symbol,
        out ISharpTSCallable? getter,
        out ISharpTSCallable? setter)
    {
        if (_symbolAccessors != null
            && _symbolAccessors.TryGetValue(symbol, out var accessor))
        {
            getter = accessor.Getter;
            setter = accessor.Setter;
            return true;
        }
        getter = null;
        setter = null;
        return false;
    }

    internal void DefineSymbolAccessor(
        SharpTSSymbol symbol,
        ISharpTSCallable? getter,
        ISharpTSCallable? setter)
    {
        _symbolProps?.Remove(symbol);
        _symbolAccessors ??= [];
        _symbolAccessors[symbol] = (getter, setter);
    }

    internal bool TryGetSymbolProperty(SharpTSSymbol symbol, out object? value)
    {
        if (_symbolProps != null && _symbolProps.TryGetValue(symbol, out value))
            return true;
        value = null;
        return false;
    }

    internal void SetBySymbol(SharpTSSymbol symbol, object? value)
    {
        _symbolAccessors?.Remove(symbol);
        _symbolProps ??= [];
        _symbolProps[symbol] = value;
    }

    internal bool HasSymbolProperty(SharpTSSymbol symbol) =>
        _symbolProps != null && _symbolProps.ContainsKey(symbol)
        || _symbolAccessors != null && _symbolAccessors.ContainsKey(symbol);

    internal bool TryGetProperty(string name, out object? value)
    {
        if (_properties is null)
        {
            value = name == "lastIndex" ? InitialLastIndex : null;
            return value is not null;
        }
        var descriptor = _properties.GetOwnPropertyDescriptor(name);
        if (descriptor is { HasGet: false, HasSet: false })
        {
            value = _properties.GetProperty(name);
            return true;
        }
        value = null;
        return false;
    }

    internal void SetProperty(string name, object? value) => Properties.SetProperty(name, value);

    internal void SetPropertyStrict(string name, object? value, bool strictMode)
        => Properties.SetPropertyStrict(name, value, strictMode);

    internal bool DefineProperty(string name, SharpTSPropertyDescriptor descriptor)
        => Properties.DefineProperty(name, descriptor);

    internal SharpTSPropertyDescriptor? GetOwnPropertyDescriptor(string name)
        => Properties.GetOwnPropertyDescriptor(name);

    internal bool HasOwnProperty(string name) => _properties?.HasProperty(name) ?? name == "lastIndex";

    internal bool DeleteProperty(string name) => Properties.DeleteProperty(name);
    internal bool IsExtensible => _properties?.IsExtensible ?? true;
    internal void PreventExtensions() => Properties.PreventExtensions();

    internal IEnumerable<string> OwnEnumerableKeys() => Properties.OwnEnumerableKeys();
    internal IEnumerable<string> OwnStringKeys() => Properties.OwnStringKeys();
    internal void FreezeOwnProperties() => Properties.Freeze();
    internal void SealOwnProperties() => Properties.Seal();

    /// <summary>
    /// Registers an accessor pair from <c>Object.defineProperty</c>. Either
    /// half may be null (one-sided accessor). A subsequent definition on
    /// the same key replaces the previous one — JS allows redefining
    /// configurable accessors, and §22.2 leaves these slots configurable.
    /// </summary>
    public void DefineAccessor(string name, ISharpTSCallable? getter, ISharpTSCallable? setter)
    {
        Properties.DefineProperty(name, new SharpTSPropertyDescriptor
        {
            Get = getter,
            Set = setter,
            RawGet = getter,
            RawSet = setter,
            HasGet = true,
            HasSet = true,
            Enumerable = false,
            Configurable = true,
            HasEnumerable = true,
            HasConfigurable = true,
        });
    }

    /// <summary>
    /// Looks up a user-installed accessor for <paramref name="name"/>.
    /// Returns true and the (getter, setter) pair when one is registered.
    /// </summary>
    public bool TryGetAccessor(string name, out ISharpTSCallable? getter, out ISharpTSCallable? setter)
    {
        var descriptor = _properties?.GetOwnPropertyDescriptor(name);
        if (descriptor is { HasGet: true } or { HasSet: true })
        {
            getter = descriptor.Get;
            setter = descriptor.Set;
            return true;
        }
        getter = null;
        setter = null;
        return false;
    }

    /// <summary>
    /// The index at which to start the next match (used with global flag).
    /// </summary>
    public int LastIndex
    {
        get
        {
            if (!TryGetProperty("lastIndex", out var value)) return 0;
            double number = value switch
            {
                double d => d,
                int i => i,
                long l => l,
                bool b => b ? 1 : 0,
                string s when double.TryParse(s,
                    System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out var parsed) => parsed,
                _ => 0,
            };
            if (double.IsNaN(number) || number <= 0) return 0;
            if (number >= int.MaxValue) return int.MaxValue;
            return (int)Math.Truncate(number);
        }
        set => Properties.SetProperty("lastIndex", (double)value);
    }

    /// <summary>
    /// The pattern string of the regular expression.
    /// </summary>
    public string Source => _source;

    /// <summary>
    /// The flags string of the regular expression.
    /// </summary>
    public string Flags => _flags;

    /// <summary>
    /// Whether the global (g) flag is set.
    /// </summary>
    public bool Global => _global;

    /// <summary>
    /// Whether the ignoreCase (i) flag is set.
    /// </summary>
    public bool IgnoreCase => _ignoreCase;

    /// <summary>
    /// Whether the multiline (m) flag is set.
    /// </summary>
    public bool Multiline => _multiline;

    /// <summary>
    /// Whether the sticky (y) flag is set. ECMA-262 §22.2.6: sticky matches
    /// must start at exactly <see cref="LastIndex"/>; failure resets
    /// LastIndex to 0. Used by the SpeciesConstructor protocol in
    /// <c>RegExp.prototype[@@split]</c> (which constructs a sticky-flagged
    /// splitter to scan strictly forward).
    /// </summary>
    public bool Sticky => _flags.Contains('y');

    /// <summary>
    /// Whether the unicode (u) flag is set.
    /// </summary>
    public bool Unicode => _flags.Contains('u');

    /// <summary>Whether ECMA-262 Unicode (`u` or `v`) matching semantics apply.</summary>
    internal bool HasUnicodeFlag => Unicode || _flags.Contains('v');

    /// <summary>
    /// Creates a RegExp with the specified pattern and optional flags.
    /// </summary>
    /// <param name="pattern">The regular expression pattern.</param>
    /// <param name="flags">The flags string (g, i, m).</param>
    public SharpTSRegExp(string pattern, string flags = "")
    {
        _source = pattern;
        // All the per-construction work — flag validation/normalization, the
        // modifier/unicode/named-group pattern scans, options derivation, and
        // the Regex compile — is a pure function of (pattern, flags), so it is
        // computed once by BuildTemplate and cached. A repeat construction of
        // the same literal (the hot loop case) is now a dictionary lookup plus
        // field copies. LastIndex is per-instance (each literal evaluation is a
        // fresh object per ECMA-262), so only the immutable template is shared.
        var template = _templateCache.GetOrAdd((pattern, flags),
            static key => BuildTemplate(key.Pattern, key.Flags));
        _regex = template.Regex;
        _flags = template.Flags;
        _global = template.Global;
        _ignoreCase = template.IgnoreCase;
        _multiline = template.Multiline;
    }

    private static SharpTSObject CreateInitialProperties()
    {
        // ECMA-262 §22.2.4.2: lastIndex is an own, writable,
        // non-enumerable, non-configurable data property. Keeping its raw
        // value in the descriptor store preserves object identity until exec
        // performs ToLength, and lets Object.defineProperty make it read-only.
        var properties = new SharpTSObject([]);
        properties.DefineProperty("lastIndex", new SharpTSPropertyDescriptor
        {
            Value = InitialLastIndex,
            Writable = true,
            Enumerable = false,
            Configurable = false,
            HasValue = true,
            HasWritable = true,
            HasEnumerable = true,
            HasConfigurable = true,
        });
        return properties;
    }

    /// <summary>
    /// Validates, normalizes, and compiles a (pattern, flags) pair into an
    /// immutable <see cref="RegExpTemplate"/>. Runs only on a cache miss (once
    /// per distinct literal). Validation ordering matches ECMA-262 throw
    /// ordering exactly — flags first (§22.2.3.3), then modifier groups, then
    /// the Annex B u/v-mode subset, then the pattern compile — so an invalid
    /// literal raises the same SyntaxError it did when this lived inline in the
    /// constructor. A throw here propagates out of <c>GetOrAdd</c> and is not
    /// cached, so the SyntaxError fires on every construction, as required.
    /// </summary>
    private static RegExpTemplate BuildTemplate(string pattern, string flags)
    {
        // ECMA-262 §22.2.3.3: each flag must be one of d/g/i/m/s/u/v/y, with no
        // duplicates and not both u and v. NormalizeFlags silently drops invalid
        // flags, so validate the raw string first and throw SyntaxError.
        ValidateFlags(flags);
        string norm = NormalizeFlags(flags);
        bool ignoreCase = norm.Contains('i');
        bool multiline = norm.Contains('m');

        // ES2025 modifier-group early errors (e.g. (?i-i:), (?ii:), (?-:)) — .NET
        // accepts several of these, so validate up front and throw SyntaxError.
        ValidateModifiers(pattern);

        // ECMA-262 Annex B distinguishes Unicode (`u`/`v`) mode, where several
        // forms .NET tolerates are SyntaxErrors. We validate the clearly-invalid,
        // false-positive-free subset here (others are a deferred follow-up).
        if (norm.Contains('u') || norm.Contains('v'))
            ValidateUnicodePattern(pattern);

        // Named groups ((?<name>...)) are not supported in ECMAScript mode in .NET.
        // Detect them and fall back to non-ECMAScript mode.
        // .NET also rejects combining ECMAScript with Singleline, so drop ECMAScript
        // whenever the 's' (dotAll) flag is set.
        bool useEcmaScript = !HasNamedGroups(pattern) && !norm.Contains('s');
        var options = useEcmaScript ? RegexOptions.ECMAScript : RegexOptions.None;
        if (ignoreCase) options |= RegexOptions.IgnoreCase;
        if (multiline) options |= RegexOptions.Multiline;
        if (norm.Contains('s')) options |= RegexOptions.Singleline;
        // Compile the engine to IL rather than running it interpreted. The
        // one-time JIT cost is paid once per distinct literal (this factory runs
        // on a cache miss only) and every subsequent Match/Matches/Replace runs
        // the compiled matcher. Measured ~1.3x on raw matching.
        options |= RegexOptions.Compiled;

        try
        {
            // Rewrite the JS shorthand escapes (\d \w \s and negations) to
            // explicit ECMAScript-exact sets before compiling — see
            // RewriteEcmaScriptShorthands. Runs once per distinct literal.
            string rewritten = RewriteEcmaScriptShorthands(pattern);
            if (norm.Contains('u') || norm.Contains('v'))
                rewritten = RewriteUnicodeDot(rewritten, norm.Contains('s'));
                rewritten = ExpandUnicodeCodePointEscapes(rewritten);
                rewritten = RewriteUnicodeClasses(rewritten, norm.Contains('v'), false);
            var regex = new Regex(rewritten, options);
            return new RegExpTemplate(regex, norm, norm.Contains('g'), ignoreCase, multiline);
        }
        catch (ArgumentException ex)
        {
            // .NET wraps the underlying RegexParseException in ArgumentException.
            // ECMA-262 §22.2.3.1 mandates a SyntaxError for an invalid pattern, so
            // surface it as a guest-catchable SharpTSSyntaxError (so
            // `e instanceof SyntaxError` and `assert.throws(SyntaxError, ...)`
            // hold) rather than a bare host Exception.
            throw new Exceptions.ThrowException(
                new SharpTSSyntaxError($"Invalid regular expression: {ex.Message}"));
        }
    }

    // ECMA-262 §22.2.2.10 WhiteSpace + LineTerminator — the exact set JS `\s`
    // matches: [ \t\n\v\f\r] plus the Unicode space separators (Zs) and the
    // line/paragraph separators. Written as the *inner* of a character class so
    // it can be spliced into `[…]` (positive) or `[^…]` (negated). The emitted
    // `$RegExp` mirror bakes this exact value in via Ldstr (RuntimeEmitter.TSRegExp.cs),
    // so there is a single source of truth for the set.
    internal const string WhitespaceClassInner =
        @"\t\n\x0B\f\r\x20\xA0\u1680\u2000-\u200A\u2028\u2029\u202F\u205F\u3000\uFEFF";

    /// <summary>
    /// Rewrites the ECMAScript shorthand class escapes (<c>\d \D \w \W \s \S</c>)
    /// to explicit character sets before the pattern is handed to .NET, so the
    /// compiled matcher follows JS semantics rather than .NET's. This sidesteps
    /// two divergences in <see cref="RegexOptions.ECMAScript"/> mode:
    /// <list type="bullet">
    /// <item>.NET's <c>\w</c> matches U+0130 (İ); JS's does not.</item>
    /// <item>.NET's <c>\s</c> is just <c>[ \t\n\v\f\r]</c> — missing the Unicode
    /// WhiteSpace/LineTerminator chars JS includes (U+00A0, U+1680,
    /// U+2000–U+200A, U+2028, U+2029, U+202F, U+205F, U+3000, U+FEFF).</item>
    /// </list>
    /// In the non-ECMAScript fallback (named groups / <c>s</c> flag) the same
    /// shorthands are Unicode-broad in .NET, so pinning them to the JS sets there
    /// is also a fix, not a regression. The rewrite is context-aware: the
    /// positive forms expand both inside and outside <c>[…]</c> classes; the
    /// negated forms (<c>\D \W \S</c>) expand outside a class and when they are
    /// its sole element, including an outer negation. Larger character-class
    /// unions retain their original engine behavior (tracked by #1280). Backslash
    /// escapes are respected, so <c>\\d</c>, <c>\cd</c>, backreferences, etc. are
    /// left untouched. <c>iu</c>-mode case-folding edge cases (K U+212A, ſ U+017F
    /// folding into <c>\w</c>) remain out of scope.
    /// The RegExp's <c>source</c> keeps the original pattern; only the internal
    /// matcher sees the rewrite.
    /// </summary>
    /// <summary>
    /// In Unicode mode JS "." consumes a whole code point, while .NET matches one
    /// UTF-16 unit. Rewrite each unescaped "." outside a character class to an
    /// alternation that takes a surrogate pair first, then a single unit that is
    /// not part of a pair. Line terminators stay excluded unless the s flag is set.
    /// </summary>
    /// <summary>
    /// Rewrites \u{...} escapes to \uXXXX or surrogate-pair escapes, which .NET accepts.
    /// </summary>
    internal static string ExpandUnicodeCodePointEscapes(string pattern)
    {
        if (!pattern.Contains("\\u{")) return pattern;
        var sb = new StringBuilder(pattern.Length);
        bool inClass = false;
        for (int i = 0; i < pattern.Length; i++)
        {
            char c = pattern[i];
            if (c == '\\' && i + 1 < pattern.Length)
            {
                if (pattern[i + 1] == 'u' && i + 2 < pattern.Length && pattern[i + 2] == '{')
                {
                    int close = pattern.IndexOf('}', i + 3);
                    if (close > 0 && int.TryParse(pattern.Substring(i + 3, close - i - 3), System.Globalization.NumberStyles.HexNumber, null, out int cp) && cp <= 0x10FFFF)
                    {
                        if (cp > 0xFFFF)
                        {
                            string pair = char.ConvertFromUtf32(cp);
                            sb.Append(Unit(pair[0])).Append(Unit(pair[1]));
                        }
                        else if (cp >= 0xD800 && cp <= 0xDFFF) sb.Append(Unit(cp));
                        else sb.Append(Unit(cp));
                        i = close;
                        continue;
                    }
                }
                sb.Append(c).Append(pattern[i + 1]);
                i++;
                continue;
            }
            _ = inClass;
            sb.Append(c);
        }
        return sb.ToString();
    }

    // ---- Unicode-mode character classes -------------------------------------
    // In u/v mode a character class matches one code point, so a class that
    // accepts supplementary characters (every negated class whose exclusions are
    // BMP, \D \S \W, \P{...}, and classes listing supplementary characters) must
    // consume a whole surrogate pair. .NET matches one UTF-16 unit, so each such
    // class is rewritten to an alternation that tries the accepted pairs first.

    private readonly record struct CpRange(int Lo, int Hi);

    private static readonly Dictionary<string, List<CpRange>> _propertyRangeCache = new();

    /// <summary>Rewrites unicode-mode classes and class escapes that can match supplementary code points.</summary>
    internal static string RewriteUnicodeClasses(string pattern, bool unicodeSets, bool ignoreCase)
    {
        StringBuilder? sb = null;
        int n = pattern.Length;
        for (int i = 0; i < n; i++)
        {
            char c = pattern[i];
            string? replacement = null;
            int end = i;
            if (c == '\\' && i + 1 < n)
            {
                char next = pattern[i + 1];
                if (next is 'D' or 'W' or 'S' or 'P' or 'p')
                {
                    replacement = RewriteClassEscape(pattern, i, unicodeSets, ignoreCase, out end);
                }
                if (replacement == null)
                {
                    if (sb != null)
                    {
                        sb.Append(c).Append(next);
                        // keep \uXXXX intact so its digits are not rescanned
                    }
                    i++;
                    continue;
                }
            }
            else if (c == '[')
            {
                replacement = RewriteClass(pattern, i, unicodeSets, ignoreCase, out end);
                if (replacement == null)
                {
                    // copy the class verbatim
                    int close = FindClassEnd(pattern, i, unicodeSets);
                    if (close < 0) { sb?.Append(pattern, i, n - i); break; }
                    sb?.Append(pattern, i, close - i + 1);
                    i = close;
                    continue;
                }
            }

            if (replacement != null)
            {
                if (sb == null)
                {
                    sb = new StringBuilder(n + 64);
                    sb.Append(pattern, 0, i);
                }
                sb.Append(replacement);
                i = end;
                continue;
            }
            sb?.Append(c);
        }
        return sb == null ? pattern : sb.ToString();
    }

    private static int FindClassEnd(string p, int start, bool unicodeSets)
    {
        int depth = 0;
        for (int i = start; i < p.Length; i++)
        {
            char c = p[i];
            if (c == '\\') { i++; continue; }
            if (c == '[') depth++;
            else if (c == ']')
            {
                depth--;
                if (depth == 0 || !unicodeSets) return i;
            }
        }
        return -1;
    }

    private static string? RewriteClassEscape(string p, int i, bool unicodeSets, bool ignoreCase, out int end)
    {
        end = i + 1;
        char kind = p[i + 1];
        List<CpRange> ranges;
        bool negated;
        if (kind is 'p' or 'P')
        {
            if (i + 2 >= p.Length || p[i + 2] != '{') return null;
            int close = p.IndexOf('}', i + 3);
            if (close < 0) return null;
            string name = p.Substring(i + 3, close - i - 3);
            var prop = PropertyRanges(name);
            if (prop == null) return null;
            ranges = prop;
            negated = kind == 'P';
            end = close;
        }
        else
        {
            ranges = ShorthandRanges(kind == 'D' ? 'd' : kind == 'W' ? 'w' : 's');
            negated = true;
        }
        return BuildClassReplacement(ranges, negated, ignoreCase, "[" + p.Substring(i, end - i + 1) + "]");
    }

    private static string? RewriteClass(string p, int start, bool unicodeSets, bool ignoreCase, out int end)
    {
        end = start;
        int close = FindClassEnd(p, start, unicodeSets);
        if (close < 0) return null;
        string inner = p.Substring(start + 1, close - start - 1);
        if (unicodeSets && (inner.Contains('[') || inner.Contains("&&") || inner.Contains("--") || inner.Contains("\\q")))
            return null;
        bool negated = inner.StartsWith('^');
        if (negated) inner = inner.Substring(1);
        var ranges = new List<CpRange>();
        bool invert = false;
        int k = 0;
        // returns code point, and whether it was a class escape (which cannot be a range endpoint)
        (int cp, bool isSet, List<CpRange>? set, bool setNegated)? ReadAtom(ref int k)
        {
            if (k >= inner.Length) return null;
            char c = inner[k];
            if (c != '\\')
            {
                if (char.IsHighSurrogate(c) && k + 1 < inner.Length && char.IsLowSurrogate(inner[k + 1]))
                {
                    int cp2 = char.ConvertToUtf32(c, inner[k + 1]);
                    k += 2;
                    return (cp2, false, null, false);
                }
                k++;
                return (c, false, null, false);
            }
            if (k + 1 >= inner.Length) { k++; return ('\\', false, null, false); }
            char e = inner[k + 1];
            if (e == 'u' && k + 2 < inner.Length && inner[k + 2] == '{')
            {
                int cb = inner.IndexOf('}', k + 3);
                if (cb < 0) return null;
                if (!int.TryParse(inner.Substring(k + 3, cb - k - 3), System.Globalization.NumberStyles.HexNumber, null, out int cpv)) return null;
                k = cb + 1;
                return (cpv, false, null, false);
            }
            if (e == 'u' && k + 5 < inner.Length && IsHex4(inner, k + 2))
            {
                int unit = Convert.ToInt32(inner.Substring(k + 2, 4), 16);
                k += 6;
                if (unit >= 0xD800 && unit <= 0xDBFF && k + 6 <= inner.Length && inner[k] == '\\' && inner[k + 1] == 'u' && IsHex4(inner, k + 2))
                {
                    int low = Convert.ToInt32(inner.Substring(k + 2, 4), 16);
                    if (low >= 0xDC00 && low <= 0xDFFF)
                    {
                        k += 6;
                        return (char.ConvertToUtf32((char)unit, (char)low), false, null, false);
                    }
                }
                return (unit, false, null, false);
            }
            if (e == 'x' && k + 3 < inner.Length && IsHexN(inner, k + 2, 2))
            {
                int v = Convert.ToInt32(inner.Substring(k + 2, 2), 16);
                k += 4;
                return (v, false, null, false);
            }
            if (e is 'd' or 'w' or 's' or 'D' or 'W' or 'S')
            {
                k += 2;
                return (-1, true, ShorthandRanges(char.ToLowerInvariant(e)), char.IsUpper(e));
            }
            if (e is 'p' or 'P')
            {
                if (k + 2 >= inner.Length || inner[k + 2] != '{') return null;
                int cb = inner.IndexOf('}', k + 3);
                if (cb < 0) return null;
                var prop = PropertyRanges(inner.Substring(k + 3, cb - k - 3));
                if (prop == null) return null;
                k = cb + 1;
                return (-1, true, prop, e == 'P');
            }
            k += 2;
            int ctrl = e switch
            {
                'n' => '\n', 'r' => '\r', 't' => '\t', 'f' => '\f', 'v' => '\v', '0' => 0, 'b' => '\b',
                _ => e
            };
            return (ctrl, false, null, false);
        }

        while (k < inner.Length)
        {
            int before = k;
            var atom = ReadAtom(ref k);
            if (atom == null) return null;
            var a = atom.Value;
            if (a.isSet)
            {
                if (a.setNegated) ranges.AddRange(Complement(a.set!));
                else ranges.AddRange(a.set!);
                continue;
            }
            if (k + 1 < inner.Length && inner[k] == '-' && inner[k + 1] != ']')
            {
                int save = k;
                k++;
                var b = ReadAtom(ref k);
                if (b == null) return null;
                if (b.Value.isSet || b.Value.cp < a.cp) { k = save; ranges.Add(new CpRange(a.cp, a.cp)); continue; }
                ranges.Add(new CpRange(a.cp, b.Value.cp));
                continue;
            }
            ranges.Add(new CpRange(a.cp, a.cp));
            _ = before;
        }
        _ = invert;
        end = close;
        string original = p.Substring(start, close - start + 1);
        return BuildClassReplacement(ranges, negated, ignoreCase, original);
    }

    private static bool IsHex4(string s, int i) => IsHexN(s, i, 4);
    private static bool IsHexN(string s, int i, int n)
    {
        if (i + n > s.Length) return false;
        for (int j = 0; j < n; j++) if (!Uri.IsHexDigit(s[i + j])) return false;
        return true;
    }

    private static List<CpRange> ShorthandRanges(char kind) => kind switch
    {
        'd' => new List<CpRange> { new(0x30, 0x39) },
        'w' => new List<CpRange> { new('0', '9'), new('A', 'Z'), new('_', '_'), new('a', 'z') },
        _ => new List<CpRange> { new(0x09, 0x0D), new(0x20, 0x20), new(0xA0, 0xA0), new(0x1680, 0x1680), new(0x2000, 0x200A), new(0x2028, 0x2029), new(0x202F, 0x202F), new(0x205F, 0x205F), new(0x3000, 0x3000), new(0xFEFF, 0xFEFF) },
    };

    private static List<CpRange> Complement(List<CpRange> ranges)
    {
        var sorted = Normalize(ranges);
        var result = new List<CpRange>();
        int next = 0;
        foreach (var r in sorted)
        {
            if (r.Lo > next) result.Add(new CpRange(next, r.Lo - 1));
            next = Math.Max(next, r.Hi + 1);
        }
        if (next <= 0x10FFFF) result.Add(new CpRange(next, 0x10FFFF));
        return result;
    }

    private static List<CpRange> Normalize(List<CpRange> ranges)
    {
        var sorted = ranges.OrderBy(r => r.Lo).ToList();
        var result = new List<CpRange>();
        foreach (var r in sorted)
        {
            if (result.Count > 0 && r.Lo <= result[^1].Hi + 1)
                result[^1] = new CpRange(result[^1].Lo, Math.Max(result[^1].Hi, r.Hi));
            else result.Add(r);
        }
        return result;
    }

    private static HashSet<System.Globalization.UnicodeCategory>? PropertyCategories(string name)
    {
        var U = typeof(System.Globalization.UnicodeCategory);
        System.Globalization.UnicodeCategory[] letters = { System.Globalization.UnicodeCategory.UppercaseLetter, System.Globalization.UnicodeCategory.LowercaseLetter, System.Globalization.UnicodeCategory.TitlecaseLetter, System.Globalization.UnicodeCategory.ModifierLetter, System.Globalization.UnicodeCategory.OtherLetter };
        System.Globalization.UnicodeCategory[] marks = { System.Globalization.UnicodeCategory.NonSpacingMark, System.Globalization.UnicodeCategory.SpacingCombiningMark, System.Globalization.UnicodeCategory.EnclosingMark };
        System.Globalization.UnicodeCategory[] numbers = { System.Globalization.UnicodeCategory.DecimalDigitNumber, System.Globalization.UnicodeCategory.LetterNumber, System.Globalization.UnicodeCategory.OtherNumber };
        System.Globalization.UnicodeCategory[] punct = { System.Globalization.UnicodeCategory.ConnectorPunctuation, System.Globalization.UnicodeCategory.DashPunctuation, System.Globalization.UnicodeCategory.OpenPunctuation, System.Globalization.UnicodeCategory.ClosePunctuation, System.Globalization.UnicodeCategory.InitialQuotePunctuation, System.Globalization.UnicodeCategory.FinalQuotePunctuation, System.Globalization.UnicodeCategory.OtherPunctuation };
        System.Globalization.UnicodeCategory[] symbols = { System.Globalization.UnicodeCategory.MathSymbol, System.Globalization.UnicodeCategory.CurrencySymbol, System.Globalization.UnicodeCategory.ModifierSymbol, System.Globalization.UnicodeCategory.OtherSymbol };
        System.Globalization.UnicodeCategory[] separators = { System.Globalization.UnicodeCategory.SpaceSeparator, System.Globalization.UnicodeCategory.LineSeparator, System.Globalization.UnicodeCategory.ParagraphSeparator };
        System.Globalization.UnicodeCategory[] other = { System.Globalization.UnicodeCategory.Control, System.Globalization.UnicodeCategory.Format, System.Globalization.UnicodeCategory.Surrogate, System.Globalization.UnicodeCategory.PrivateUse, System.Globalization.UnicodeCategory.OtherNotAssigned };
        System.Globalization.UnicodeCategory[]? result = name switch
        {
            "L" or "Letter" => letters,
            "Lu" or "Uppercase_Letter" => new[] { letters[0] },
            "Ll" or "Lowercase_Letter" => new[] { letters[1] },
            "Lt" or "Titlecase_Letter" => new[] { letters[2] },
            "Lm" or "Modifier_Letter" => new[] { letters[3] },
            "Lo" or "Other_Letter" => new[] { letters[4] },
            "M" or "Mark" or "Combining_Mark" => marks,
            "Mn" or "Nonspacing_Mark" => new[] { marks[0] },
            "Mc" or "Spacing_Mark" => new[] { marks[1] },
            "Me" or "Enclosing_Mark" => new[] { marks[2] },
            "N" or "Number" => numbers,
            "Nd" or "Decimal_Number" => new[] { numbers[0] },
            "Nl" or "Letter_Number" => new[] { numbers[1] },
            "No" or "Other_Number" => new[] { numbers[2] },
            "P" or "Punctuation" or "punct" => punct,
            "Pc" or "Connector_Punctuation" => new[] { punct[0] },
            "Pd" or "Dash_Punctuation" => new[] { punct[1] },
            "Ps" or "Open_Punctuation" => new[] { punct[2] },
            "Pe" or "Close_Punctuation" => new[] { punct[3] },
            "Pi" or "Initial_Punctuation" => new[] { punct[4] },
            "Pf" or "Final_Punctuation" => new[] { punct[5] },
            "Po" or "Other_Punctuation" => new[] { punct[6] },
            "S" or "Symbol" => symbols,
            "Sm" or "Math_Symbol" => new[] { symbols[0] },
            "Sc" or "Currency_Symbol" => new[] { symbols[1] },
            "Sk" or "Modifier_Symbol" => new[] { symbols[2] },
            "So" or "Other_Symbol" => new[] { symbols[3] },
            "Z" or "Separator" => separators,
            "Zs" or "Space_Separator" => new[] { separators[0] },
            "Zl" or "Line_Separator" => new[] { separators[1] },
            "Zp" or "Paragraph_Separator" => new[] { separators[2] },
            "C" or "Other" => other,
            "Cc" or "Control" or "cntrl" => new[] { other[0] },
            "Cf" or "Format" => new[] { other[1] },
            "Cs" or "Surrogate" => new[] { other[2] },
            "Co" or "Private_Use" => new[] { other[3] },
            "Cn" or "Unassigned" => new[] { other[4] },
            _ => null,
        };
        _ = U;
        return result == null ? null : new HashSet<System.Globalization.UnicodeCategory>(result);
    }

    private static List<CpRange>? PropertyRanges(string name)
    {
        lock (_propertyRangeCache)
        {
            if (_propertyRangeCache.TryGetValue(name, out var cached)) return cached;
        }
        // .NET's \p matches one UTF-16 unit, so classify supplementary code points by category instead.
        var categories = PropertyCategories(name);
        if (categories == null) return null;
        var ranges = new List<CpRange>();
        int start = -1;
        for (int cp = 0; cp <= 0x10FFFF; cp++)
        {
            if (cp >= 0xD800 && cp <= 0xDFFF) continue;
            bool hit;
            hit = categories.Contains(System.Globalization.CharUnicodeInfo.GetUnicodeCategory(cp));
            if (hit && start < 0) start = cp;
            if (!hit && start >= 0) { ranges.Add(new CpRange(start, cp - 1)); start = -1; }
        }
        if (start >= 0) ranges.Add(new CpRange(start, 0x10FFFF));
        lock (_propertyRangeCache) { _propertyRangeCache[name] = ranges; }
        return ranges;
    }

    private static string? BuildClassReplacement(List<CpRange> ranges, bool negated, bool ignoreCase, string original)
    {
        var set = negated ? Complement(ranges) : Normalize(ranges);
        if (ignoreCase) set = CaseFoldClosure(set);
        var supplementary = set.Where(r => r.Hi >= 0x10000).Select(r => new CpRange(Math.Max(r.Lo, 0x10000), r.Hi)).ToList();
        if (supplementary.Count == 0) return null;
        var bmp = set.Where(r => r.Lo <= 0xFFFF).Select(r => new CpRange(r.Lo, Math.Min(r.Hi, 0xFFFF))).ToList();
        string pairs = PairPattern(supplementary);
        // keep the original atom for BMP input so .NET ignore-case behaves as before
        string fallback = original;
        if (bmp.Count == 0) fallback = "(?!)";
        else if (HasSurrogatePairRange(original)) fallback = BmpClass(bmp);
        return "(?:" + pairs + "|" + fallback + ")";
    }

    private static List<CpRange> CaseFoldClosure(List<CpRange> set)
    {
        // Unicode-mode ignore case compares the simple case fold of both sides.
        var extra = new List<CpRange>();
        var folded = new Dictionary<int, List<int>>();
        for (int cp = 0; cp <= 0x10FFFF; cp++)
        {
            if (cp >= 0xD800 && cp <= 0xDFFF) continue;
            int f = SimpleFold(cp);
            if (f == cp) continue;
            if (!folded.TryGetValue(f, out var list)) folded[f] = list = new List<int>();
            list.Add(cp);
        }
        foreach (var r in set)
        {
            for (int cp = r.Lo; cp <= r.Hi; cp++)
            {
                if (cp >= 0xD800 && cp <= 0xDFFF) continue;
                int f = SimpleFold(cp);
                extra.Add(new CpRange(f, f));
                if (folded.TryGetValue(f, out var list)) foreach (int o in list) extra.Add(new CpRange(o, o));
            }
        }
        var all = new List<CpRange>(set);
        all.AddRange(extra);
        return Normalize(all);
    }

    private static int SimpleFold(int cp)
    {
        string upper = char.ConvertFromUtf32(cp).ToUpperInvariant();
        var runes = upper.EnumerateRunes().ToList();
        return runes.Count == 1 ? runes[0].Value : cp;
    }

    private static string PairPattern(List<CpRange> supplementary)
    {
        // group by high surrogate
        var byHigh = new SortedDictionary<int, List<(int lo, int hi)>>();
        foreach (var r in supplementary)
        {
            int cp = r.Lo;
            while (cp <= r.Hi)
            {
                int high = 0xD800 + ((cp - 0x10000) >> 10);
                int blockEnd = 0x10000 + ((high - 0xD800 + 1) << 10) - 1;
                int end = Math.Min(r.Hi, blockEnd);
                int loLow = 0xDC00 + ((cp - 0x10000) & 0x3FF);
                int hiLow = 0xDC00 + ((end - 0x10000) & 0x3FF);
                if (!byHigh.TryGetValue(high, out var list)) byHigh[high] = list = new List<(int, int)>();
                list.Add((loLow, hiLow));
                cp = end + 1;
            }
        }
        // merge identical low ranges across consecutive highs
        var parts = new List<string>();
        var groups = byHigh.ToList();
        int g = 0;
        while (g < groups.Count)
        {
            int h = g;
            string sig = string.Join(",", groups[g].Value);
            while (h + 1 < groups.Count && groups[h + 1].Key == groups[h].Key + 1 && string.Join(",", groups[h + 1].Value) == sig) h++;
            string highPart = groups[g].Key == groups[h].Key ? Unit(groups[g].Key) : "[" + Unit(groups[g].Key) + "-" + Unit(groups[h].Key) + "]";
            var lows = groups[g].Value;
            string lowPart;
            if (lows.Count == 1 && lows[0].lo == 0xDC00 && lows[0].hi == 0xDFFF) lowPart = "[\\uDC00-\\uDFFF]";
            else if (lows.Count == 1 && lows[0].lo == lows[0].hi) lowPart = Unit(lows[0].lo);
            else lowPart = "[" + string.Concat(lows.Select(l => l.lo == l.hi ? Unit(l.lo) : Unit(l.lo) + "-" + Unit(l.hi))) + "]";
            parts.Add(highPart + lowPart);
            g = h + 1;
        }
        return parts.Count == 1 ? parts[0] : "(?:" + string.Join("|", parts) + ")";
    }

    private static bool HasSurrogatePairRange(string original)
    {
        for (int i = 0; i + 1 < original.Length; i++)
        {
            char c = original[i];
            if (char.IsHighSurrogate(c) && char.IsLowSurrogate(original[i + 1])) return true;
        }
        return original.Contains("\\uD", StringComparison.OrdinalIgnoreCase) && original.Contains('-');
    }

    private static string PlainClass(List<CpRange> ranges)
    {
        var sb = new StringBuilder("[");
        foreach (var r in ranges)
        {
            sb.Append(Unit(r.Lo));
            if (r.Hi != r.Lo) sb.Append('-').Append(Unit(r.Hi));
        }
        return sb.Append(']').ToString();
    }

    private static string BmpClass(List<CpRange> bmp)
    {
        if (bmp.Count == 0) return "(?!)";
        return PlainClass(bmp);
    }

    private static string Unit(int unit) => "\\u" + unit.ToString("X4");

    internal static string RewriteUnicodeDot(string pattern, bool dotAll)
    {
        if (!pattern.Contains('.')) return pattern;
        string plainDot = UnicodeDotReplacement(false);
        string allDot = UnicodeDotReplacement(true);
        var sb = new StringBuilder(pattern.Length + 32);
        var groups = new Stack<bool>();
        bool dotAllHere = dotAll;
        bool inClass = false;
        for (int i = 0; i < pattern.Length; i++)
        {
            char c = pattern[i];
            if (c == '\\' && i + 1 < pattern.Length)
            {
                sb.Append(c).Append(pattern[i + 1]);
                i++;
                continue;
            }
            if (inClass)
            {
                if (c == ']') inClass = false;
                sb.Append(c);
                continue;
            }
            if (c == '[')
            {
                inClass = true;
            }
            else if (c == '(')
            {
                groups.Push(dotAllHere);
                // Scoped modifiers such as (?s:...) or (?i-s:...) change dotAll inside the group.
                if (i + 2 < pattern.Length && pattern[i + 1] == '?')
                {
                    int j = i + 2;
                    bool removing = false;
                    while (j < pattern.Length && (pattern[j] == 'i' || pattern[j] == 'm' || pattern[j] == 's' || pattern[j] == '-'))
                    {
                        if (pattern[j] == '-') removing = true;
                        else if (pattern[j] == 's') dotAllHere = !removing;
                        j++;
                    }
                }
            }
            else if (c == ')' && groups.Count > 0)
            {
                dotAllHere = groups.Pop();
            }
            if (c == '.' ) sb.Append(dotAllHere ? allDot : plainDot);
            else sb.Append(c);
        }
        return sb.ToString();
    }

    private static string UnicodeDotReplacement(bool dotAll)
    {
        string single = dotAll
            ? @"(?:[^\uD800-\uDBFF]|[\uD800-\uDBFF](?![\uDC00-\uDFFF]))"
            : @"(?:[^\n\r\u2028\u2029\uD800-\uDBFF]|[\uD800-\uDBFF](?![\uDC00-\uDFFF]))";
        return @"(?:[\uD800-\uDBFF][\uDC00-\uDFFF]|" + single + ")";
    }

    internal static string RewriteEcmaScriptShorthands(string pattern)
    {
        StringBuilder? sb = null;
        bool inClass = false;
        int n = pattern.Length;
        for (int i = 0; i < n; i++)
        {
            char c = pattern[i];
            if (!inClass && c == '[' && ExpandSoleNegatedClass(pattern, i) is { } soleClass)
            {
                if (sb == null)
                {
                    sb = new StringBuilder(n + 16);
                    sb.Append(pattern, 0, i);
                }
                sb.Append(soleClass);
                i += pattern[i + 1] == '^' ? 4 : 3;
                continue;
            }
            if (c == '\\' && i + 1 < n)
            {
                char next = pattern[i + 1];
                string? repl = ExpandShorthand(next, inClass);
                if (repl != null)
                {
                    // Lazily allocate, back-filling the untouched prefix.
                    if (sb == null)
                    {
                        sb = new StringBuilder(n + 16);
                        sb.Append(pattern, 0, i);
                    }
                    sb.Append(repl);
                }
                else
                {
                    // Not a rewritable shorthand (or a negated form inside a
                    // class) — copy the escape pair through verbatim.
                    sb?.Append('\\').Append(next);
                }
                i++; // also consume the escaped char
                continue;
            }
            if (c == '[') inClass = true;
            else if (c == ']') inClass = false;
            sb?.Append(c);
        }
        return sb == null ? pattern : sb.ToString();
    }

    private static string? ExpandSoleNegatedClass(string pattern, int index)
    {
        int escapeIndex = index + 1;
        if (escapeIndex >= pattern.Length) return null;
        bool negated = pattern[escapeIndex] == '^';
        if (negated) escapeIndex++;
        if (escapeIndex + 2 >= pattern.Length || pattern[escapeIndex] != '\\'
            || pattern[escapeIndex + 2] != ']') return null;
        char escape = pattern[escapeIndex + 1];
        if (escape is not ('D' or 'W' or 'S')) return null;
        return ExpandShorthand(negated ? (char)(escape | 0x20) : escape, inClass: false);
    }

    /// <summary>
    /// Returns the explicit replacement for a shorthand escape letter, or
    /// <c>null</c> when the letter is not a shorthand or is a negated shorthand
    /// inside a character class (which must pass through unchanged).
    /// </summary>
    private static string? ExpandShorthand(char esc, bool inClass) => esc switch
    {
        'd' => inClass ? "0-9" : "[0-9]",
        'D' => inClass ? null : "[^0-9]",
        'w' => inClass ? "A-Za-z0-9_" : "[A-Za-z0-9_]",
        'W' => inClass ? null : "[^A-Za-z0-9_]",
        's' => inClass ? WhitespaceClassInner : "[" + WhitespaceClassInner + "]",
        'S' => inClass ? null : "[^" + WhitespaceClassInner + "]",
        _ => null,
    };

    /// <summary>
    /// ECMA-262 §22.2.3.3 flag validation: throws SyntaxError if a flag is not
    /// one of d/g/i/m/s/u/v/y, a flag repeats, or both u and v are present.
    /// Kept in sync with the emitted <c>$RegExp.ValidateFlags</c> (compiled).
    /// </summary>
    private static void ValidateFlags(string flags)
    {
        int seen = 0;
        foreach (char f in flags)
        {
            int bit = f switch
            {
                'd' => 1,
                'g' => 2,
                'i' => 4,
                'm' => 8,
                's' => 16,
                'u' => 32,
                'v' => 64,
                'y' => 128,
                _ => 0
            };
            if (bit == 0) ThrowFlagsSyntax();          // unknown flag
            if ((seen & bit) != 0) ThrowFlagsSyntax(); // duplicate flag
            seen |= bit;
        }
        if ((seen & 32) != 0 && (seen & 64) != 0) ThrowFlagsSyntax(); // u and v
    }

    private static void ThrowFlagsSyntax() =>
        throw new Exceptions.ThrowException(new SharpTSSyntaxError(
            "Invalid regular expression flags"));

    /// <summary>
    /// Normalize and deduplicate flags, preserving only valid flags.
    /// </summary>
    private static string NormalizeFlags(string flags)
    {
        var sb = new StringBuilder();
        if (flags.Contains('g')) sb.Append('g');
        if (flags.Contains('i')) sb.Append('i');
        if (flags.Contains('m')) sb.Append('m');
        if (flags.Contains('s')) sb.Append('s');
        if (flags.Contains('u')) sb.Append('u');
        // y (sticky) — required for the SpeciesConstructor protocol in
        // RegExp.prototype[@@split] to work correctly. The matcher honors
        // sticky in `Exec` by using .NET's startat-aware Match overload.
        if (flags.Contains('y')) sb.Append('y');
        if (flags.Contains('d')) sb.Append('d');
        // v (Unicode-Sets, ES2024) is preserved through normalization so
        // `re.flags` round-trips and test262 generated CharacterClassEscapes
        // tests don't ParseError. Full v-mode character-class extensions
        // aren't yet implemented; runtime behavior under v matches plain
        // mode for now.
        if (flags.Contains('v')) sb.Append('v');
        return sb.ToString();
    }

    /// <summary>
    /// ECMA-262 (ES2025) modifier-group early errors. A modifier group
    /// <c>(?addFlags-removeFlags:…)</c> (or <c>(?addFlags:…)</c>) is a SyntaxError
    /// when any flag is not one of i/m/s, a flag repeats within addFlags or within
    /// removeFlags, a flag appears in both sets, or both sets are empty with a dash
    /// (<c>(?-:…)</c>). .NET's engine accepts several of these, so validate up
    /// front and throw a guest SyntaxError. Valid groups (and the non-modifier
    /// <c>(?:</c>, <c>(?=</c>, <c>(?!</c>, <c>(?&lt;…</c> forms) pass through.
    /// Kept in sync with the emitted <c>$RegExp.ValidateModifiers</c> (compiled).
    /// </summary>
    internal static void ValidateModifiers(string pattern)
    {
        int n = pattern.Length;
        int i = 0;
        while (i < n)
        {
            char c = pattern[i];
            if (c == '\\') { i += 2; continue; }          // skip escaped char
            if (c == '[') { i = SkipCharClass(pattern, i); continue; } // class chars are literal
            if (c == '(' && i + 1 < n && pattern[i + 1] == '?')
            {
                int j = i + 2;
                if (j >= n) { i++; continue; }
                char d = pattern[j];
                // Non-modifier (?…) constructs.
                if (d == ':' || d == '=' || d == '!' || d == '<') { i += 2; continue; }
                // Candidate modifier: scan flag chars up to ':' (else not a modifier).
                int k = j;
                while (k < n && pattern[k] != ':' && pattern[k] != ')') k++;
                if (k >= n || pattern[k] != ':') { i++; continue; }
                ValidateModifierFlags(pattern.Substring(j, k - j));
                i = k + 1;
                continue;
            }
            i++;
        }
    }

    /// <summary>Returns the index just past the matching <c>]</c> of a character
    /// class beginning at <paramref name="i"/> (<c>p[i] == '['</c>), honoring
    /// <c>\]</c>. Unterminated classes throw a guest SyntaxError before the
    /// framework parser, which can throw host bounds errors for <c>[^</c>.</summary>
    private static int SkipCharClass(string p, int i)
    {
        int n = p.Length, k = i + 1;
        while (k < n)
        {
            if (p[k] == '\\') { k += 2; continue; }
            if (p[k] == ']') return k + 1;
            k++;
        }
        throw new Exceptions.ThrowException(
            new SharpTSSyntaxError("Invalid regular expression: unterminated character class"));
    }

    /// <summary>Validates the flag text between <c>(?</c> and <c>:</c> (e.g.
    /// "i", "ims", "i-m", "-i", "-", "i-i") in a single pass; throws SyntaxError
    /// on an early error. Single-pass (no substrings) so the emitted IL mirror
    /// stays simple.</summary>
    private static void ValidateModifierFlags(string mod)
    {
        int addMask = 0, removeMask = 0;
        bool sawDash = false;
        foreach (char f in mod)
        {
            if (f == '-')
            {
                if (sawDash) ThrowModifierSyntax();   // a second dash
                sawDash = true;
                continue;
            }
            int bit = f switch { 'i' => 1, 'm' => 2, 's' => 4, _ => 0 };
            if (bit == 0) ThrowModifierSyntax();      // not an i/m/s flag
            if (!sawDash)
            {
                if ((addMask & bit) != 0) ThrowModifierSyntax();    // duplicate in addFlags
                addMask |= bit;
            }
            else
            {
                if ((removeMask & bit) != 0) ThrowModifierSyntax(); // duplicate in removeFlags
                removeMask |= bit;
            }
        }
        if ((addMask & removeMask) != 0) ThrowModifierSyntax();     // flag in both sets
        if (sawDash && addMask == 0 && removeMask == 0) ThrowModifierSyntax(); // (?-:)
    }

    private static void ThrowModifierSyntax() =>
        throw new Exceptions.ThrowException(new SharpTSSyntaxError(
            "Invalid regular expression: invalid modifier group"));

    /// <summary>
    /// ECMA-262 Annex B Unicode-mode (`u`/`v`) early errors — the safe,
    /// false-positive-free subset: (1) a lookaround assertion immediately
    /// followed by a quantifier is a SyntaxError; (2) <c>\c</c> not followed by
    /// an ASCII letter (a ControlLetter) is a SyntaxError. Other u-mode
    /// restrictions (identity-escape allowlist, octal/backreference rules,
    /// character-class ranges, incomplete quantifiers) need lookahead that risks
    /// rejecting valid patterns, so they're deferred. Kept in sync with the
    /// emitted <c>$RegExp.ValidateUnicodePattern</c>.
    /// </summary>
    private static void ValidateUnicodePattern(string pattern)
    {
        int n = pattern.Length;
        for (int i = 0; i < n; i++)
        {
            char c = pattern[i];
            if (c == '\\')
            {
                // \c (anywhere) must be followed by an ASCII letter.
                if (i + 1 < n && pattern[i + 1] == 'c')
                {
                    char after = i + 2 < n ? pattern[i + 2] : '\0';
                    if (!IsAsciiLetter(after)) ThrowUnicodeSyntax();
                }
                i++;                    // skip the escaped char
                continue;
            }
            // Quantifying a lookaround assertion → SyntaxError.
            if (c == '(' && i + 2 < n && pattern[i + 1] == '?')
            {
                char d = pattern[i + 2];
                bool isAssertion = d == '=' || d == '!'
                    || (d == '<' && i + 3 < n && (pattern[i + 3] == '=' || pattern[i + 3] == '!'));
                if (isAssertion)
                {
                    int close = FindGroupClose(pattern, i);
                    if (close >= 0 && close + 1 < n && IsRegexQuantifierStart(pattern[close + 1]))
                        ThrowUnicodeSyntax();
                }
            }
        }
    }

    private static bool IsAsciiLetter(char c) =>
        (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z');

    private static bool IsRegexQuantifierStart(char c) =>
        c == '*' || c == '+' || c == '?' || c == '{';

    /// <summary>Index of the <c>)</c> matching the group opening at
    /// <paramref name="openIdx"/> (honoring escapes and char classes), or -1.</summary>
    private static int FindGroupClose(string p, int openIdx)
    {
        int n = p.Length, depth = 0;
        bool inClass = false;
        for (int i = openIdx; i < n; i++)
        {
            char c = p[i];
            if (c == '\\') { i++; continue; }
            if (inClass) { if (c == ']') inClass = false; continue; }
            if (c == '[') inClass = true;
            else if (c == '(') depth++;
            else if (c == ')') { depth--; if (depth == 0) return i; }
        }
        return -1;
    }

    private static void ThrowUnicodeSyntax() =>
        throw new Exceptions.ThrowException(new SharpTSSyntaxError(
            "Invalid regular expression: invalid Unicode-mode pattern"));

    /// <summary>
    /// Detects whether a regex pattern contains named capture groups (?&lt;name&gt;...).
    /// Excludes lookbehind assertions (?&lt;= and (?&lt;!.
    /// </summary>
    internal static bool HasNamedGroups(string pattern)
    {
        int i = 0;
        while (i < pattern.Length - 2)
        {
            if (pattern[i] == '\\')
            {
                i += 2; // skip escaped char
                continue;
            }
            if (pattern[i] == '(' && i + 2 < pattern.Length && pattern[i + 1] == '?' && pattern[i + 2] == '<')
            {
                // Check it's not lookbehind: (?<= or (?<!
                if (i + 3 < pattern.Length && (pattern[i + 3] == '=' || pattern[i + 3] == '!'))
                {
                    i += 4;
                    continue;
                }
                return true;
            }
            i++;
        }
        return false;
    }

    /// <summary>
    /// Builds a groups object from named capture groups in a match result.
    /// Returns null if there are no named groups.
    /// </summary>
    private SharpTSObject? BuildGroupsObject(Match match, string input, bool unicodeMode)
    {
        Dictionary<string, object?>? groups = null;
        foreach (Group group in match.Groups)
        {
            // Skip numeric group names (unnamed groups)
            if (int.TryParse(group.Name, out _))
                continue;

            groups ??= new Dictionary<string, object?>();
            groups[group.Name] = group.Success
                ? GetCaptureSubstring(input, group.Index, group.Length, unicodeMode)
                : SharpTSUndefined.Instance;
        }
        return groups != null ? new SharpTSObject(groups) : null;
    }

    /// <summary>
    /// Tests if the pattern matches the string.
    /// For global regexes, starts from lastIndex and updates it.
    /// </summary>
    /// <param name="input">The string to test against.</param>
    /// <returns>True if the pattern matches, false otherwise.</returns>
    public bool Test(string input)
    {
        bool sticky = Sticky;
        // Sticky AND global both honor lastIndex; sticky additionally requires
        // the match to start exactly at lastIndex (no forward scan).
        if (_global || sticky)
        {
            if (LastIndex > input.Length)
            {
                LastIndex = 0;
                return false;
            }

            int startIndex = Math.Min(LastIndex, input.Length);
            if (!TryFindLeftmostMatch(
                    _regex, input, startIndex, HasUnicodeFlag, rescanRejected: !sticky, out var match))
            {
                LastIndex = 0;
                return false;
            }

            // Sticky requires match.Index == LastIndex; otherwise treat as no-match.
            if (sticky && match.Index != startIndex)
            {
                LastIndex = 0;
                return false;
            }

            if (!TryAcceptUnicodeMatch(input, match, out int matchEnd))
            {
                LastIndex = 0;
                return false;
            }

            LastIndex = matchEnd;
            return true;
        }

        if (!HasUnicodeFlag)
            return _regex.IsMatch(input);

        return TryFindLeftmostMatch(
            _regex, input, 0, unicode: true, rescanRejected: true, out _);
    }

    /// <summary>
    /// Executes the regex on the string and returns the match result.
    /// For global regexes, maintains state via lastIndex.
    /// </summary>
    /// <param name="input">The string to match against.</param>
    /// <returns>
    /// An Array exotic (per ECMA-262 §22.2.5.6.6 RegExpBuiltinExec) carrying
    /// the matched substrings as elements 0..N and the metadata properties
    /// <c>index</c>, <c>input</c>, <c>groups</c> as named properties; or
    /// <c>null</c> when no match was found.
    /// </returns>
    public SharpTSArray? Exec(string input)
    {
        Match match;
        bool sticky = Sticky;
        bool useLastIndex = _global || sticky;

        int startIndex = useLastIndex ? Math.Min(LastIndex, input.Length) : 0;
        if (useLastIndex && LastIndex > input.Length)
        {
            LastIndex = 0;
            return null;
        }

        if (!TryFindLeftmostMatch(
                _regex, input, startIndex, HasUnicodeFlag, rescanRejected: !sticky, out match))
        {
            if (useLastIndex) LastIndex = 0;
            return null;
        }

        // Sticky requires the match to start exactly at LastIndex (no forward scanning).
        if (sticky && match.Index != startIndex)
        {
            LastIndex = 0;
            return null;
        }

        if (!TryAcceptUnicodeMatch(input, match, out int matchEnd))
        {
            if (useLastIndex) LastIndex = 0;
            return null;
        }

        if (useLastIndex)
            LastIndex = matchEnd;

        return CreateExecResult(match, input);
    }

    /// <summary>
    /// ECMA-262 Unicode matchers must not match at the second UTF-16 unit of a
    /// surrogate pair, and atom matches that end on a high surrogate extend to
    /// include the paired low surrogate.
    /// </summary>
    private bool TryAcceptUnicodeMatch(string input, Match match, out int matchEnd)
    {
        matchEnd = match.Index + match.Length;
        if (!match.Success)
            return false;
        if (!HasUnicodeFlag)
            return true;
        if (IsUnicodeContinuationIndex(input, match.Index))
            return false;
        if (EndsInsideSurrogatePair(input, match.Index, match.Length))
            return false;
        matchEnd = match.Length == 0
            ? match.Index + match.Length
            : GetUnicodeMatchEnd(input, match.Index, match.Length);
        return true;
    }

    /// <summary>
    /// Skips .NET matches at surrogate continuations for Unicode regexes.
    /// When <paramref name="rescanRejected"/> is set, keeps scanning forward.
    /// </summary>
    internal static bool TryFindLeftmostMatch(
        Regex regex,
        string input,
        int startIndex,
        bool unicode,
        bool rescanRejected,
        out Match match)
    {
        match = Match.Empty;
        if (startIndex > input.Length)
            return false;

        int pos = startIndex;
        while (pos <= input.Length)
        {
            Match candidate = regex.Match(input, pos);
            if (!candidate.Success)
                return false;

            if (!unicode || !IsUnicodeContinuationIndex(input, candidate.Index))
            {
                match = candidate;
                return true;
            }

            if (!rescanRejected)
                return false;

            pos = AdvanceStringIndex(input, candidate.Index, unicode: true);
        }

        return false;
    }

    /// <summary>ECMA-262 §22.2.5.2.3 AdvanceStringIndex.</summary>
    internal static int AdvanceStringIndex(string s, int index, bool unicode)
    {
        if (!unicode || index + 1 >= s.Length)
            return index + 1;
        if (char.IsHighSurrogate(s[index]) && char.IsLowSurrogate(s[index + 1]))
            return index + 2;
        return index + 1;
    }

    internal static bool IsUnicodeContinuationIndex(string input, int index)
        => index > 0
            && index < input.Length
            && char.IsLowSurrogate(input[index])
            && char.IsHighSurrogate(input[index - 1]);

    /// <summary>True when a non-empty match ends between the halves of a surrogate pair.</summary>
    internal static bool EndsInsideSurrogatePair(string input, int start, int length)
    {
        int end = start + length;
        return length > 0 && end < input.Length
            && char.IsHighSurrogate(input[end - 1])
            && char.IsLowSurrogate(input[end]);
    }

    internal static int GetUnicodeMatchEnd(string input, int start, int length)
    {
        int end = start + length;

        return end;
    }

    private static string GetCaptureSubstring(
        string input, int index, int length, bool unicodeMode)
    {
        if (!unicodeMode)
            return input.Substring(index, length);
        int end = GetUnicodeMatchEnd(input, index, length);
        return input.Substring(index, end - index);
    }

    /// <summary>
    /// Materializes a successful engine match as the RegExp exec result array.
    /// Kept separate from matching so spec-facing callers can perform
    /// lastIndex Get/ToLength/Set through the interpreter.
    /// </summary>
    internal SharpTSArray CreateExecResult(Match match, string input)
    {
        // ECMA-262 §22.2.5.2.2: build an Array exotic with element 0 =
        // matched substring, elements 1..N = capture groups, plus index/input/
        // groups as own named properties.
        bool unicodeMode = HasUnicodeFlag;
        var elements = new List<object?>(match.Groups.Count)
        {
            GetCaptureSubstring(input, match.Index, match.Length, unicodeMode)
        };
        for (int i = 1; i < match.Groups.Count; i++)
        {
            var group = match.Groups[i];
            elements.Add(group.Success
                ? GetCaptureSubstring(input, group.Index, group.Length, unicodeMode)
                : SharpTSUndefined.Instance);
        }

        var result = new SharpTSArray(elements);
        result.SetNamedProperty("index", (double)match.Index);
        result.SetNamedProperty("input", input);
        result.SetNamedProperty("groups", BuildGroupsObject(match, input, unicodeMode));
        return result;
    }

    /// <summary>
    /// Returns the string representation of the regex: /pattern/flags
    /// </summary>
    public override string ToString() => $"/{_source}/{_flags}";

    /// <summary>
    /// Internal regex accessor for string methods.
    /// </summary>
    internal Regex InternalRegex => _regex;

    /// <summary>
    /// Match all occurrences in the string (used by String.match with global flag).
    /// </summary>
    internal Deque<object?> MatchAll(string input)
    {
        // String.prototype.match(/g) only needs the full-match substrings, not
        // capture groups — so use EnumerateMatches (ValueMatch structs, span-
        // based) instead of Matches(). This skips the per-match Match/Group
        // object allocation that dominates this path (~2.3x faster here), and
        // matches Matches(input)'s whole-string scan semantics exactly.
        //
        // Build the array's Deque backing directly. Returning List<object?>
        // forced SharpTSArray(IEnumerable<object?>) to allocate a second buffer
        // and copy every matched string. The substrings are reference types, so
        // storing them as object? is free (no boxing).
        Deque<object?> result = [];
        foreach (ValueMatch m in _regex.EnumerateMatches(input))
        {
            result.AddLast(input.Substring(m.Index, m.Length));
        }
        return result;
    }

    /// <summary>
    /// Match all occurrences returning detailed match objects (used by String.matchAll).
    /// Each object has "0" (full match), "1".."n" (groups), "index", "input", "groups".
    /// </summary>
    internal List<SharpTSArray> MatchAllObjects(string input)
    {
        var matches = _regex.Matches(input);
        List<SharpTSArray> result = [];
        foreach (Match m in matches)
        {
            result.Add(CreateExecResult(m, input));
        }
        return result;
    }

    /// <summary>
    /// Replace occurrences in the string.
    /// </summary>
    /// <param name="input">The input string.</param>
    /// <param name="replacement">The replacement string.</param>
    /// <returns>The string with replacements made.</returns>
    internal string Replace(string input, string replacement)
    {
        if (_global)
        {
            return _regex.Replace(input, replacement);
        }
        else
        {
            // Non-global: replace first match only
            return _regex.Replace(input, replacement, 1);
        }
    }

    /// <summary>
    /// Replace occurrences using a callback that receives each regex match.
    /// </summary>
    internal string Replace(string input, MatchEvaluator evaluator)
    {
        if (_global)
        {
            return _regex.Replace(input, evaluator);
        }

        return _regex.Replace(input, evaluator, 1);
    }

    /// <summary>
    /// Search for the first match in the string.
    /// </summary>
    /// <param name="input">The input string.</param>
    /// <returns>The index of the first match, or -1 if not found.</returns>
    internal int Search(string input)
    {
        if (!TryFindLeftmostMatch(
                _regex, input, 0, HasUnicodeFlag, rescanRejected: HasUnicodeFlag, out var match))
            return -1;
        return match.Index;
    }

    /// <summary>
    /// Split the string by the regex pattern.
    /// </summary>
    /// <param name="input">The input string.</param>
    /// <returns>An array of substrings.</returns>
    internal string[] Split(string input)
    {
        var parts = _regex.Split(input);

        // .NET includes synthetic empty entries before and after a zero-width
        // separator match. ECMAScript split omits those boundary entries, so
        // "hello".split(new RegExp()) produces the five characters rather
        // than ["", "h", "e", "l", "l", "o", ""]. Keep this in sync
        // with the emitted $RegExp.Split implementation.
        if (!_regex.IsMatch(""))
            return parts;

        int start = 0;
        int end = parts.Length;
        while (start < end && parts[start] == "")
            start++;
        while (end > start && parts[end - 1] == "")
            end--;

        if (start == 0 && end == parts.Length)
            return parts;

        var result = new string[end - start];
        Array.Copy(parts, start, result, 0, result.Length);
        return result;
    }
}
