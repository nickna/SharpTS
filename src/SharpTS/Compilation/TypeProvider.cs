using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using SharpTS.Diagnostics.Exceptions;

namespace SharpTS.Compilation;

/// <summary>
/// Provides type resolution for IL compilation using runtime types.
/// </summary>
/// <remarks>
/// <para>
/// Uses typeof() directly for fast compilation. The AssemblyReferenceRewriter (from the
/// NickNa.PEPacker package) is used as a post-processing step to rewrite System.Private.CoreLib
/// references to SDK reference assemblies. It runs when --ref-asm is enabled, and also whenever the
/// emitted assembly references SharpTS regardless of that flag — see the `_useReferenceAssemblies ||
/// hasSharpTsReference` condition in <see cref="ILCompiler.SaveArtifacts"/>.
/// </para>
/// <para>
/// This class is also a named Native AOT reflection seam, alongside
/// <c>ManagedDotNetInterop</c>, <c>ManagedStructuralClrReflection</c>,
/// <c>ManagedEmittedShapeReflection</c>, and <c>ManagedOutputRuntimeReflection</c> — but with a
/// deliberately different policy: it carries suppressions and <em>no</em>
/// IsDynamicCodeSupported guard, because its lookups run in the native compiler by design. The
/// invariant that makes that safe is stated in <see cref="EmitMetadataLookupJustification"/>:
/// every result is serialized into emitted IL as a metadata token, never invoked through
/// reflection in the native host, and IlcGenerateCompleteTypeMetadata (mandatory, owned by
/// src/SharpTS/SharpTS.csproj) keeps name-based lookups resolvable. Do not copy this suppression pattern to
/// code whose reflection results are invoked — that belongs behind one of the guarded seams.
/// </para>
/// </remarks>
public class TypeProvider
{
    private const string EmitMetadataLookupJustification =
        "TypeProvider resolves required framework metadata for serialization into emitted IL; the native host does not invoke these members through reflection. Complete type metadata is generated for the compiler, and native compile smoke tests exercise this lookup seam.";

    private readonly Assembly _coreAssembly;
    private readonly ConcurrentDictionary<string, Type> _typeCache = new();
    private readonly ConcurrentDictionary<(Type, string, Type[]), MethodInfo> _methodCache = new(new MethodCacheKeyComparer());
    private readonly ConcurrentDictionary<(Type, string), PropertyInfo> _propertyCache = new();
    private readonly ConcurrentDictionary<(Type, Type[]), ConstructorInfo> _ctorCache = new(new CtorCacheKeyComparer());
    private readonly ConditionalWeakTable<Type, EmittedTypeMetadataCache> _emittedTypeCaches = new();

    private sealed class EmittedTypeMetadataCache
    {
        internal ConcurrentDictionary<(string, Type[]), MethodInfo> Methods { get; } =
            new(new MethodSignatureComparer());

        internal ConcurrentDictionary<string, PropertyInfo> Properties { get; } = new();

        internal ConcurrentDictionary<Type[], ConstructorInfo> Constructors { get; } =
            new(new TypeArrayComparer());
    }

    /// <summary>
    /// Returns whether metadata involving <paramref name="type"/> is safe to retain in the
    /// process-wide provider caches. Emitted types belong to a single compilation; caching a
    /// lookup that mentions one would root its dynamic assembly for the rest of the process.
    /// </summary>
    private static bool IsCacheableMetadataType(Type type)
    {
        if (type is TypeBuilder or GenericTypeParameterBuilder)
            return false;

        if (type.HasElementType)
            return IsCacheableMetadataType(type.GetElementType()!);

        if (type.IsGenericType &&
            type.GetGenericArguments().Any(argument => !IsCacheableMetadataType(argument)))
        {
            return false;
        }

        return !type.Assembly.IsDynamic && !type.IsCollectible;
    }

    private sealed class MethodSignatureComparer : IEqualityComparer<(string, Type[])>
    {
        public bool Equals((string, Type[]) x, (string, Type[]) y)
        {
            return x.Item1 == y.Item1 && TypeArrayComparer.Instance.Equals(x.Item2, y.Item2);
        }

        public int GetHashCode((string, Type[]) obj)
        {
            var hash = new HashCode();
            hash.Add(obj.Item1);
            TypeArrayComparer.AddToHash(ref hash, obj.Item2);
            return hash.ToHashCode();
        }
    }

    private sealed class TypeArrayComparer : IEqualityComparer<Type[]>
    {
        internal static TypeArrayComparer Instance { get; } = new();

        public bool Equals(Type[]? x, Type[]? y)
        {
            if (ReferenceEquals(x, y))
                return true;
            if (x == null || y == null || x.Length != y.Length)
                return false;

            for (var i = 0; i < x.Length; i++)
            {
                if (x[i] != y[i])
                    return false;
            }

            return true;
        }

        public int GetHashCode(Type[] obj)
        {
            var hash = new HashCode();
            AddToHash(ref hash, obj);
            return hash.ToHashCode();
        }

        internal static void AddToHash(ref HashCode hash, Type[] types)
        {
            foreach (var type in types)
                hash.Add(type);
        }
    }

    /// <summary>
    /// Comparer for method cache keys with Type[] array comparison.
    /// </summary>
    private class MethodCacheKeyComparer : IEqualityComparer<(Type, string, Type[])>
    {
        public bool Equals((Type, string, Type[]) x, (Type, string, Type[]) y)
        {
            if (x.Item1 != y.Item1 || x.Item2 != y.Item2) return false;
            if (x.Item3.Length != y.Item3.Length) return false;
            for (int i = 0; i < x.Item3.Length; i++)
                if (x.Item3[i] != y.Item3[i]) return false;
            return true;
        }

        public int GetHashCode((Type, string, Type[]) obj)
        {
            var hash = new HashCode();
            hash.Add(obj.Item1);
            hash.Add(obj.Item2);
            foreach (var t in obj.Item3)
                hash.Add(t);
            return hash.ToHashCode();
        }
    }

    /// <summary>
    /// Comparer for constructor cache keys with Type[] array comparison.
    /// </summary>
    private class CtorCacheKeyComparer : IEqualityComparer<(Type, Type[])>
    {
        public bool Equals((Type, Type[]) x, (Type, Type[]) y)
        {
            if (x.Item1 != y.Item1) return false;
            if (x.Item2.Length != y.Item2.Length) return false;
            for (int i = 0; i < x.Item2.Length; i++)
                if (x.Item2[i] != y.Item2[i]) return false;
            return true;
        }

        public int GetHashCode((Type, Type[]) obj)
        {
            var hash = new HashCode();
            hash.Add(obj.Item1);
            foreach (var t in obj.Item2)
                hash.Add(t);
            return hash.ToHashCode();
        }
    }

    /// <summary>
    /// Gets the singleton TypeProvider instance.
    /// </summary>
    public static TypeProvider Runtime { get; } = new(typeof(object).Assembly);

    /// <summary>
    /// Gets the core assembly (System.Private.CoreLib).
    /// </summary>
    public Assembly CoreAssembly => _coreAssembly;

    private TypeProvider(Assembly coreAssembly)
    {
        _coreAssembly = coreAssembly;
    }

    #region Core Types

    public Type Object => Resolve("System.Object");
    [DynamicallyAccessedMembers(
        DynamicallyAccessedMemberTypes.PublicMethods |
        DynamicallyAccessedMemberTypes.PublicProperties |
        DynamicallyAccessedMemberTypes.PublicConstructors)]
    public Type String => typeof(string);
    public Type Double => Resolve("System.Double");
    public Type Boolean => Resolve("System.Boolean");
    public Type Int32 => Resolve("System.Int32");
    public Type Int64 => Resolve("System.Int64");
    public Type Void => Resolve("System.Void");
    public Type Char => Resolve("System.Char");
    public Type Byte => Resolve("System.Byte");
    public Type ValueType => Resolve("System.ValueType");

    #endregion

    #region Common Types

    public Type Type => Resolve("System.Type");
    public Type Delegate => Resolve("System.Delegate");
    public Type MulticastDelegate => Resolve("System.MulticastDelegate");
    public Type Attribute => Resolve("System.Attribute");
    public Type ParamArrayAttribute => Resolve("System.ParamArrayAttribute");
    public Type Exception => Resolve("System.Exception");
    public Type NotSupportedException => Resolve("System.NotSupportedException");
    public Type ArgumentException => Resolve("System.ArgumentException");
    public Type InvalidOperationException => Resolve("System.InvalidOperationException");
    public Type TargetInvocationException => Resolve("System.Reflection.TargetInvocationException");
    public Type DateTime => Resolve("System.DateTime");
    public Type TimeSpan => Resolve("System.TimeSpan");
    public Type Guid => Resolve("System.Guid");
    public Type Convert => Resolve("System.Convert");
    public Type Math => Resolve("System.Math");
    public Type Console => Resolve("System.Console");
    public Type Environment => Resolve("System.Environment");
    public Type Activator => Resolve("System.Activator");
    public Type Random => Resolve("System.Random");
    public Type Stopwatch => Resolve("System.Diagnostics.Stopwatch");
    public Type StackTrace => Resolve("System.Diagnostics.StackTrace");
    public Type StackFrame => Resolve("System.Diagnostics.StackFrame");
    public Type Interlocked => Resolve("System.Threading.Interlocked");
    public Type Version => Resolve("System.Version");
    public Type GC => Resolve("System.GC");
    public Type Process => Resolve("System.Diagnostics.Process");
    public Type ProcessStartInfo => Resolve("System.Diagnostics.ProcessStartInfo");

    #endregion

    #region Reflection Types

    public Type MethodBase => Resolve("System.Reflection.MethodBase");
    public Type MethodInfo => Resolve("System.Reflection.MethodInfo");
    public Type MethodInvoker => Resolve("System.Reflection.MethodInvoker");
    public Type RuntimeMethodHandle => Resolve("System.RuntimeMethodHandle");
    public Type RuntimeTypeHandle => Resolve("System.RuntimeTypeHandle");

    #endregion

    #region Nullable and Arrays

    public Type NullableOpen => Resolve("System.Nullable`1");
    public Type ArrayType => Resolve("System.Array");
    public Type ObjectArray => MakeArrayType(Object);
    public Type StringArray => MakeArrayType(String);
    public Type BoolArray => MakeArrayType(Boolean);
    public Type DoubleArray => MakeArrayType(Double);
    public Type Int32Array => MakeArrayType(Int32);
    public Type ByteArray => MakeArrayType(Byte);
    public Type CharArray => MakeArrayType(Char);
    public Type StringSplitOptions => Resolve("System.StringSplitOptions");

    #endregion

    #region Collections

    public Type ListOpen => Resolve("System.Collections.Generic.List`1");
    public Type DictionaryOpen => Resolve("System.Collections.Generic.Dictionary`2");
    public Type HashSetOpen => Resolve("System.Collections.Generic.HashSet`1");
    public Type QueueOpen => Resolve("System.Collections.Generic.Queue`1");
    public Type IEnumerableOpen => Resolve("System.Collections.Generic.IEnumerable`1");
    public Type IEnumeratorOpen => Resolve("System.Collections.Generic.IEnumerator`1");
    public Type ICollectionOpen => Resolve("System.Collections.Generic.ICollection`1");
    public Type IListOpen => Resolve("System.Collections.Generic.IList`1");
    public Type KeyValuePairOpen => Resolve("System.Collections.Generic.KeyValuePair`2");
    public Type IEnumerable => Resolve("System.Collections.IEnumerable");
    public Type IEnumerator => Resolve("System.Collections.IEnumerator");
    public Type ConditionalWeakTableOpen => Resolve("System.Runtime.CompilerServices.ConditionalWeakTable`2");
    public Type ConcurrentDictionaryOpen => Resolve("System.Collections.Concurrent.ConcurrentDictionary`2");
    public Type ConcurrentQueueOpen => Resolve("System.Collections.Concurrent.ConcurrentQueue`1");
    public Type ConcurrentQueueOfObject => MakeGenericType(ConcurrentQueueOpen, Object);
    public Type IEqualityComparerOpen => Resolve("System.Collections.Generic.IEqualityComparer`1");
    public Type EqualityComparerOpen => Resolve("System.Collections.Generic.EqualityComparer`1");
    public Type RuntimeHelpers => Resolve("System.Runtime.CompilerServices.RuntimeHelpers");

    public Type ListOfObject => MakeGenericType(ListOpen, Object);
    public Type ListOfObjectNullable => typeof(List<object?>);
    public Type IEqualityComparerOfObject => MakeGenericType(IEqualityComparerOpen, Object);
    public Type IEqualityComparerOfString => MakeGenericType(IEqualityComparerOpen, String);
    public Type IEqualityComparerOfDouble => MakeGenericType(IEqualityComparerOpen, Double);
    public Type EqualityComparerOfDouble => MakeGenericType(EqualityComparerOpen, Double);
    public Type StringComparer => Resolve("System.StringComparer");
    public Type DictionaryObjectObject => MakeGenericType(DictionaryOpen, Object, Object);
    public Type DictionaryDoubleDouble => MakeGenericType(DictionaryOpen, Double, Double);
    public Type DictionaryStringObject => MakeGenericType(DictionaryOpen, String, Object);
    public Type IEnumerableOfObject => MakeGenericType(IEnumerableOpen, Object);
    public Type IEnumeratorOfObject => MakeGenericType(IEnumeratorOpen, Object);
    public Type IEnumerableOfString => MakeGenericType(IEnumerableOpen, String);
    public Type IEnumeratorOfString => MakeGenericType(IEnumeratorOpen, String);
    public Type IListOfObject => MakeGenericType(IListOpen, Object);
    public Type ICollectionOfObject => MakeGenericType(ICollectionOpen, Object);
    public Type KeyValuePairStringObject => MakeGenericType(KeyValuePairOpen, String, Object);
    public Type DictionaryStringObjectEnumerator => GetMethodNoParams(DictionaryStringObject, "GetEnumerator").ReturnType;
    public Type HashSetOfString => MakeGenericType(HashSetOpen, String);
    public Type HashSetOfObject => MakeGenericType(HashSetOpen, Object);
    public Type ConditionalWeakTableObjectObject => MakeGenericType(ConditionalWeakTableOpen, Object, Object);
    public Type ConditionalWeakTableObjectString => MakeGenericType(ConditionalWeakTableOpen, Object, String);
    public Type ConditionalWeakTable => ConditionalWeakTableObjectObject;  // Alias for Object.freeze/seal tracking
    public Type WeakReferenceOpen => Resolve("System.WeakReference`1");
    public Type WeakReferenceObject => MakeGenericType(WeakReferenceOpen, Object);

    // Per-iteration loop-binding reference cell (#650). StrongBox<object> is a BCL
    // type, so emitting it keeps compiled standalone DLLs free of a SharpTS.dll
    // dependency. The body and every capturing closure share one StrongBox per
    // iteration so closures observe end-of-iteration mutations of the loop variable.
    public Type StrongBoxOpen => Resolve("System.Runtime.CompilerServices.StrongBox`1");
    public Type StrongBoxOfObject => MakeGenericType(StrongBoxOpen, Object);

    /// <summary>The <c>StrongBox&lt;object&gt;(object value)</c> constructor.</summary>
    public ConstructorInfo StrongBoxOfObjectCtor =>
        GetConstructors(StrongBoxOfObject).Single(c => c.GetParameters().Length == 1);

    /// <summary>The public <c>StrongBox&lt;object&gt;.Value</c> field.</summary>
    public FieldInfo StrongBoxOfObjectValueField => GetField(StrongBoxOfObject, "Value");

    #endregion

    #region Tasks and Async

    public Type Task => Resolve("System.Threading.Tasks.Task");
    public Type TaskOpen => Resolve("System.Threading.Tasks.Task`1");
    public Type ValueTask => Resolve("System.Threading.Tasks.ValueTask");
    public Type ValueTaskOpen => Resolve("System.Threading.Tasks.ValueTask`1");
    public Type TaskCompletionSourceOpen => Resolve("System.Threading.Tasks.TaskCompletionSource`1");
    public Type CancellationToken => Resolve("System.Threading.CancellationToken");
    public Type CancellationTokenSource => Resolve("System.Threading.CancellationTokenSource");
    public Type TaskContinuationOptions => Resolve("System.Threading.Tasks.TaskContinuationOptions");
    public Type TaskScheduler => Resolve("System.Threading.Tasks.TaskScheduler");
    public Type Monitor => Resolve("System.Threading.Monitor");
    public Type SemaphoreSlim => Resolve("System.Threading.SemaphoreSlim");
    public Type IntPtr => Resolve("System.IntPtr");

    public Type TaskOfObject => MakeGenericType(TaskOpen, Object);
    public Type TaskCompletionSourceOfObject => MakeGenericType(TaskCompletionSourceOpen, Object);

    #endregion

    #region Async State Machine Types

    public Type AsyncTaskMethodBuilder => Resolve("System.Runtime.CompilerServices.AsyncTaskMethodBuilder");
    public Type AsyncTaskMethodBuilderOpen => Resolve("System.Runtime.CompilerServices.AsyncTaskMethodBuilder`1");
    public Type AsyncVoidMethodBuilder => Resolve("System.Runtime.CompilerServices.AsyncVoidMethodBuilder");
    public Type IAsyncStateMachine => Resolve("System.Runtime.CompilerServices.IAsyncStateMachine");
    public Type TaskAwaiter => Resolve("System.Runtime.CompilerServices.TaskAwaiter");
    public Type TaskAwaiterOpen => Resolve("System.Runtime.CompilerServices.TaskAwaiter`1");
    public Type TaskAwaiterOfObject => MakeGenericType(TaskAwaiterOpen, Object);

    // Specialized async types for Promises
    public Type AsyncTaskMethodBuilderOfObject => MakeGenericType(AsyncTaskMethodBuilderOpen, Object);
    public Type TaskOfObjectArray => MakeGenericType(TaskOpen, ObjectArray);
    public Type TaskAwaiterOfObjectArray => MakeGenericType(TaskAwaiterOpen, ObjectArray);
    public Type ListOfTaskOfObject => MakeGenericType(ListOpen, TaskOfObject);
    public Type TaskOfTaskOfObject => MakeGenericType(TaskOpen, TaskOfObject);
    public Type TaskAwaiterOfTaskOfObject => MakeGenericType(TaskAwaiterOpen, TaskOfObject);

    #endregion

    #region Async Enumerable Types (for async generators)

    public Type IAsyncEnumerableOpen => Resolve("System.Collections.Generic.IAsyncEnumerable`1");
    public Type IAsyncEnumeratorOpen => Resolve("System.Collections.Generic.IAsyncEnumerator`1");
    public Type IAsyncDisposable => Resolve("System.IAsyncDisposable");
    public Type ManualResetValueTaskSourceCoreOpen => Resolve("System.Threading.Tasks.Sources.ManualResetValueTaskSourceCore`1");
    public Type IValueTaskSourceOpen => Resolve("System.Threading.Tasks.Sources.IValueTaskSource`1");
    public Type ValueTaskSourceStatus => Resolve("System.Threading.Tasks.Sources.ValueTaskSourceStatus");

    public Type IAsyncEnumerableOfObject => MakeGenericType(IAsyncEnumerableOpen, Object);
    public Type IAsyncEnumeratorOfObject => MakeGenericType(IAsyncEnumeratorOpen, Object);
    public Type ValueTaskOfBool => MakeGenericType(ValueTaskOpen, Boolean);
    public Type ValueTaskAwaiterOpen => Resolve("System.Runtime.CompilerServices.ValueTaskAwaiter`1");
    public Type ValueTaskAwaiterOfBool => MakeGenericType(ValueTaskAwaiterOpen, Boolean);
    public Type ManualResetValueTaskSourceCoreOfBool => MakeGenericType(ManualResetValueTaskSourceCoreOpen, Boolean);
    public Type IValueTaskSourceOfBool => MakeGenericType(IValueTaskSourceOpen, Boolean);

    #endregion

    #region Reflection Types (extended)

    public Type PropertyInfo => Resolve("System.Reflection.PropertyInfo");
    public Type FieldInfo => Resolve("System.Reflection.FieldInfo");
    public Type FieldInfoArray => MakeArrayType(FieldInfo);
    public Type ConstructorInfo => Resolve("System.Reflection.ConstructorInfo");
    public Type ParameterInfo => Resolve("System.Reflection.ParameterInfo");
    public Type Assembly => Resolve("System.Reflection.Assembly");
    public Type BindingFlags => Resolve("System.Reflection.BindingFlags");
    public Type Binder => Resolve("System.Reflection.Binder");
    public Type ParameterModifier => Resolve("System.Reflection.ParameterModifier");

    #endregion

    #region Date/Time Types

    public Type DateTimeKind => Resolve("System.DateTimeKind");

    #endregion

    #region Numeric Types

    public Type BigInteger => Resolve("System.Numerics.BigInteger");
    public Type Decimal => Resolve("System.Decimal");
    public Type Single => Resolve("System.Single");
    public Type UInt32 => Resolve("System.UInt32");
    public Type UInt64 => Resolve("System.UInt64");
    public Type Int16 => Resolve("System.Int16");
    public Type UInt16 => Resolve("System.UInt16");
    public Type SByte => Resolve("System.SByte");

    #endregion

    #region Regex

    public Type Regex => Resolve("System.Text.RegularExpressions.Regex");
    public Type RegexOptions => Resolve("System.Text.RegularExpressions.RegexOptions");
    public Type Match => Resolve("System.Text.RegularExpressions.Match");
    public Type MatchCollection => Resolve("System.Text.RegularExpressions.MatchCollection");
    public Type Group => Resolve("System.Text.RegularExpressions.Group");
    public Type GroupCollection => Resolve("System.Text.RegularExpressions.GroupCollection");

    #endregion

    #region Other Common Types

    public Type StringBuilder => Resolve("System.Text.StringBuilder");
    public Type StringComparison => Resolve("System.StringComparison");
    public Type Encoding => Resolve("System.Text.Encoding");
    public Type Stream => Resolve("System.IO.Stream");
    public Type TextReader => Resolve("System.IO.TextReader");
    public Type TextWriter => Resolve("System.IO.TextWriter");
    public Type IDictionary => Resolve("System.Collections.IDictionary");
    public Type IDictionaryEnumerator => Resolve("System.Collections.IDictionaryEnumerator");
    public Type DictionaryEntry => Resolve("System.Collections.DictionaryEntry");
    public Type IDisposable => Resolve("System.IDisposable");
    public Type Uri => Resolve("System.Uri");
    public Type UriKind => Resolve("System.UriKind");
    public Type OSPlatform => Resolve("System.Runtime.InteropServices.OSPlatform");
    public Type RuntimeInformation => Resolve("System.Runtime.InteropServices.RuntimeInformation");
    public Type StreamReader => Resolve("System.IO.StreamReader");

    #endregion

    #region IO Types (for built-in modules)

    public Type Path => Resolve("System.IO.Path");
    public Type Directory => Resolve("System.IO.Directory");
    public Type File => Resolve("System.IO.File");
    public Type FileInfo => Resolve("System.IO.FileInfo");
    public Type DirectoryInfo => Resolve("System.IO.DirectoryInfo");
    public Type FileNotFoundException => Resolve("System.IO.FileNotFoundException");
    public Type DirectoryNotFoundException => Resolve("System.IO.DirectoryNotFoundException");
    public Type IOException => Resolve("System.IO.IOException");

    #endregion

    #region JSON Serialization

    public Type JsonSerializer => Resolve("System.Text.Json.JsonSerializer");
    public Type JsonSerializerOptions => Resolve("System.Text.Json.JsonSerializerOptions");

    #endregion

    #region Crypto Types

    public Type IncrementalHash => typeof(System.Security.Cryptography.IncrementalHash);
    public Type HashAlgorithmName => typeof(System.Security.Cryptography.HashAlgorithmName);
    public Type RandomNumberGenerator => typeof(System.Security.Cryptography.RandomNumberGenerator);
    public Type Aes => typeof(System.Security.Cryptography.Aes);
    public Type AesGcm => typeof(System.Security.Cryptography.AesGcm);
    public Type ICryptoTransform => typeof(System.Security.Cryptography.ICryptoTransform);
    public Type CipherMode => typeof(System.Security.Cryptography.CipherMode);
    public Type PaddingMode => typeof(System.Security.Cryptography.PaddingMode);
    public Type CryptographicOperations => typeof(System.Security.Cryptography.CryptographicOperations);
    public Type HKDF => typeof(System.Security.Cryptography.HKDF);
    public Type RSA => typeof(System.Security.Cryptography.RSA);
    public Type RSAEncryptionPadding => typeof(System.Security.Cryptography.RSAEncryptionPadding);

    #endregion

    #region Span Types

    public Type SpanOfByte => typeof(Span<byte>);
    public Type ReadOnlySpanOfByte => typeof(ReadOnlySpan<byte>);

    #endregion

    #region List<double> and List<bool> Types (typed array backing stores)

    public Type ListOfDouble => MakeGenericType(ListOpen, Double);
    public Type ListOfBool => MakeGenericType(ListOpen, Boolean);

    #endregion

    #region List<byte> Types

    public Type ListOfByte => MakeGenericType(ListOpen, Byte);
    public Type IEnumerableOfByte => MakeGenericType(IEnumerableOpen, Byte);

    #endregion

    #region List<string> Types

    public Type ListOfString => MakeGenericType(ListOpen, String);

    private ConstructorInfo? _listOfStringDefaultCtor;
    public ConstructorInfo ListOfStringDefaultCtor =>
        _listOfStringDefaultCtor ??= GetDefaultConstructor(ListOfString);

    private MethodInfo? _listOfStringAdd;
    public MethodInfo ListOfStringAdd =>
        _listOfStringAdd ??= GetMethod(ListOfString, "Add", String);

    private MethodInfo? _listOfStringToArray;
    public MethodInfo ListOfStringToArray =>
        _listOfStringToArray ??= GetMethodNoParams(ListOfString, "ToArray");

    private MethodInfo? _listOfStringGetCount;
    public MethodInfo ListOfStringGetCount =>
        _listOfStringGetCount ??= GetMethodNoParams(ListOfString, "get_Count");

    private MethodInfo? _listOfStringGetItem;
    public MethodInfo ListOfStringGetItem =>
        _listOfStringGetItem ??= GetMethod(ListOfString, "get_Item", Int32);

    #endregion

    #region Func and Action Delegates

    public Type ActionOpen1 => Resolve("System.Action`1");
    public Type ActionOpen2 => Resolve("System.Action`2");
    public Type FuncOpen1 => Resolve("System.Func`1");
    public Type FuncOpen2 => Resolve("System.Func`2");
    public Type FuncOpen3 => Resolve("System.Func`3");

    // Specialized Action types for async continuations
    public Type ActionTaskOfObjectAndObject => MakeGenericType(ActionOpen2, TaskOfObject, Object);
    public Type ActionOfTask => MakeGenericType(ActionOpen1, Task);

    // Specialized Func types for bound methods
    public Type FuncObjectArrayToObject => MakeGenericType(FuncOpen2, ObjectArray, Object);

    #endregion

    #region Type Resolution Methods

    /// <summary>
    /// Resolves a type by its full name.
    /// </summary>
    public Type Resolve(string fullName)
    {
        // The same assembly-qualified name can resolve to different type identities
        // in a contextual load scope. Do not consult or publish the default cache.
        if (AssemblyLoadContext.CurrentContextualReflectionContext != null)
            return ResolveCore(fullName);
        if (_typeCache.TryGetValue(fullName, out var cached))
            return cached;
        var type = ResolveCore(fullName);
        return IsCacheableMetadataType(type) ? _typeCache.GetOrAdd(fullName, type) : type;
    }

    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2026",
        Justification = EmitMetadataLookupJustification)]
    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2057",
        Justification = EmitMetadataLookupJustification)]
    private Type ResolveCore(string fullName)
    {
        var type = Type.GetType(fullName, throwOnError: false);
        if (type == null)
        {
            // Try common assemblies
            type = typeof(object).Assembly.GetType(fullName)
                ?? typeof(List<>).Assembly.GetType(fullName)
                ?? typeof(Task).Assembly.GetType(fullName)
                ?? typeof(System.Collections.Concurrent.ConcurrentDictionary<,>).Assembly.GetType(fullName)
                ?? typeof(System.Text.RegularExpressions.Regex).Assembly.GetType(fullName)
                ?? typeof(System.Numerics.BigInteger).Assembly.GetType(fullName)
                ?? typeof(System.Console).Assembly.GetType(fullName)
                ?? typeof(System.Text.StringBuilder).Assembly.GetType(fullName)
                ?? typeof(System.Convert).Assembly.GetType(fullName)
                ?? typeof(System.Text.Json.JsonSerializer).Assembly.GetType(fullName)
                ?? typeof(System.Diagnostics.Process).Assembly.GetType(fullName)
                ?? typeof(System.Diagnostics.Stopwatch).Assembly.GetType(fullName)
                ?? typeof(System.Uri).Assembly.GetType(fullName)
                ?? typeof(System.Runtime.InteropServices.RuntimeInformation).Assembly.GetType(fullName);
        }

        if (type == null)
            throw new CompileException($"Could not resolve type: {fullName}");

        return type;
    }

    /// <summary>
    /// Creates a generic type from an open generic definition and type arguments.
    /// This is the emit path's chokepoint for generic instantiation (#1324 gate): under Native
    /// AOT, a RUNTIME generic definition rejects builder-type arguments with
    /// PlatformNotSupportedException ("created by a custom ReflectionContext"), where CoreCLR
    /// returns a TypeBuilderInstantiation. The fallback constructs the persisted
    /// reflection-emit implementation's TypeBuilderInstantiation directly — the same shape
    /// PersistedAssemblyBuilder's own TypeBuilder.MakeGenericType produces, so the metadata
    /// writer consumes it identically.
    /// </summary>
    public Type MakeGenericType(Type genericDefinition, params Type[] typeArguments)
    {
        return EmitGenerics.MakeGenericType(genericDefinition, typeArguments);
    }

    /// <summary>
    /// Creates an array type for the specified element type.
    /// </summary>
    [UnconditionalSuppressMessage(
        "AOT",
        "IL3050",
        Justification = EmitMetadataLookupJustification)]
    public Type MakeArrayType(Type elementType)
    {
        return elementType.MakeArrayType();
    }

    /// <summary>
    /// Creates a nullable type for the specified value type.
    /// </summary>
    public Type MakeNullable(Type valueType)
    {
        return MakeGenericType(NullableOpen, valueType);
    }

    #endregion

    #region Cached Method References

    private MethodInfo? _convertToDoubleFromObject;
    private MethodInfo? _methodBaseGetMethodFromHandle;
    private MethodInfo? _stringBuilderAppendString;
    private MethodInfo? _stringBuilderAppendChar;
    private MethodInfo? _stringConcat2;
    private MethodInfo? _mathMinInt32;
    private MethodInfo? _mathMaxInt32;
    private MethodInfo? _arrayCopy5;
    private MethodInfo? _stringOpEquality;
    private MethodInfo? _doubleIsNaN;

    /// <summary>
    /// Gets the Convert.ToDouble(object) method for converting boxed values to double.
    /// </summary>
    public MethodInfo ConvertToDoubleFromObject =>
        _convertToDoubleFromObject ??= GetMethod(Convert, "ToDouble", Object);

    /// <summary>
    /// Gets the MethodBase.GetMethodFromHandle(RuntimeMethodHandle) method.
    /// </summary>
    public MethodInfo MethodBaseGetMethodFromHandle =>
        _methodBaseGetMethodFromHandle ??= GetMethod(MethodBase, "GetMethodFromHandle", RuntimeMethodHandle);

    private MethodInfo? _methodBaseGetMethodFromHandleWithType;

    /// <summary>
    /// Gets the MethodBase.GetMethodFromHandle(RuntimeMethodHandle, RuntimeTypeHandle)
    /// overload — required when the declaring type is generic or a TypeBuilder whose
    /// token alone can't resolve the method.
    /// </summary>
    public MethodInfo MethodBaseGetMethodFromHandleWithType =>
        _methodBaseGetMethodFromHandleWithType ??=
            GetMethod(MethodBase, "GetMethodFromHandle", RuntimeMethodHandle, RuntimeTypeHandle);

    /// <summary>
    /// Emits the canonical "load a MethodInfo at runtime from a metadata token"
    /// block in its two-token, declaring-type-qualified form:
    /// <c>Ldtoken method; Ldtoken method.DeclaringType; Call GetMethodFromHandle(handle, typeHandle); Castclass MethodInfo</c>.
    /// Use this form when the declaring type may be generic or emitted (TypeBuilder).
    /// </summary>
    public void EmitLoadMethodInfo(ILGenerator il, MethodInfo method)
    {
        il.Emit(OpCodes.Ldtoken, method);
        il.Emit(OpCodes.Ldtoken, method.DeclaringType!);
        il.Emit(OpCodes.Call, MethodBaseGetMethodFromHandleWithType);
        il.Emit(OpCodes.Castclass, MethodInfo);
    }

    /// <summary>
    /// Emits the single-token form of the MethodInfo load:
    /// <c>Ldtoken method; Call GetMethodFromHandle(handle); Castclass MethodInfo</c>.
    /// Only valid when the declaring type is non-generic and resolvable from the
    /// method token alone (the established form at all state-machine emit sites).
    /// </summary>
    public void EmitLoadMethodInfoViaHandle(ILGenerator il, MethodInfo method)
    {
        il.Emit(OpCodes.Ldtoken, method);
        il.Emit(OpCodes.Call, MethodBaseGetMethodFromHandle);
        il.Emit(OpCodes.Castclass, MethodInfo);
    }

    /// <summary>
    /// Gets the StringBuilder.Append(string) method.
    /// </summary>
    public MethodInfo StringBuilderAppendString =>
        _stringBuilderAppendString ??= GetMethod(StringBuilder, "Append", String);

    /// <summary>
    /// Gets the StringBuilder.Append(char) method.
    /// </summary>
    public MethodInfo StringBuilderAppendChar =>
        _stringBuilderAppendChar ??= GetMethod(StringBuilder, "Append", Char);

    /// <summary>
    /// Gets the string.Concat(string, string) method.
    /// </summary>
    public MethodInfo StringConcat2 =>
        _stringConcat2 ??= GetMethod(String, "Concat", String, String);

    private MethodInfo? _stringConcatObjObj;

    /// <summary>
    /// Gets the string.Concat(object, object) method. Null-safe (a null arg
    /// stringifies to ""); used to splice a runtime value into a diagnostic
    /// message without risking an NRE on ToString.
    /// </summary>
    public MethodInfo StringConcatObjectObject =>
        _stringConcatObjObj ??= GetMethod(String, "Concat", Object, Object);

    /// <summary>
    /// Gets the Math.Min(int, int) method.
    /// </summary>
    public MethodInfo MathMinInt32 =>
        _mathMinInt32 ??= GetMethod(Math, "Min", Int32, Int32);

    /// <summary>
    /// Gets the Math.Max(int, int) method.
    /// </summary>
    public MethodInfo MathMaxInt32 =>
        _mathMaxInt32 ??= GetMethod(Math, "Max", Int32, Int32);

    /// <summary>
    /// Gets the Array.Copy(Array, int, Array, int, int) method.
    /// </summary>
    public MethodInfo ArrayCopy5 =>
        _arrayCopy5 ??= GetMethod(ArrayType, "Copy", ArrayType, Int32, ArrayType, Int32, Int32);

    /// <summary>
    /// Gets the string.op_Equality(string, string) method for string equality comparison.
    /// </summary>
    public MethodInfo StringOpEquality =>
        _stringOpEquality ??= GetMethod(String, "op_Equality", String, String);

    /// <summary>
    /// Gets the double.IsNaN(double) method.
    /// </summary>
    public MethodInfo DoubleIsNaN =>
        _doubleIsNaN ??= GetMethod(Double, "IsNaN", Double);

    // Additional method caches
    private MethodInfo? _uriUnescapeDataString;
    private MethodInfo? _uriEscapeDataString;
    private MethodInfo? _convertToHexString;
    private MethodInfo? _convertToBase64String;
    private MethodInfo? _convertFromHexString;
    private MethodInfo? _convertFromBase64String;
    private MethodInfo? _fieldInfoGetValue;

    /// <summary>
    /// Gets the Uri.UnescapeDataString(string) method.
    /// </summary>
    public MethodInfo UriUnescapeDataString =>
        _uriUnescapeDataString ??= GetMethod(Uri, "UnescapeDataString", String);

    /// <summary>
    /// Gets the Uri.EscapeDataString(string) method.
    /// </summary>
    public MethodInfo UriEscapeDataString =>
        _uriEscapeDataString ??= GetMethod(Uri, "EscapeDataString", String);

    /// <summary>
    /// Gets the Convert.ToHexString(byte[]) method.
    /// </summary>
    public MethodInfo ConvertToHexString =>
        _convertToHexString ??= GetMethod(Convert, "ToHexString", ByteArray);

    /// <summary>
    /// Gets the Convert.ToBase64String(byte[]) method.
    /// </summary>
    public MethodInfo ConvertToBase64String =>
        _convertToBase64String ??= GetMethod(Convert, "ToBase64String", ByteArray);

    /// <summary>
    /// Gets the Convert.FromHexString(string) method.
    /// </summary>
    public MethodInfo ConvertFromHexString =>
        _convertFromHexString ??= GetMethod(Convert, "FromHexString", String);

    /// <summary>
    /// Gets the Convert.FromBase64String(string) method.
    /// </summary>
    public MethodInfo ConvertFromBase64String =>
        _convertFromBase64String ??= GetMethod(Convert, "FromBase64String", String);

    /// <summary>
    /// Gets the FieldInfo.GetValue(object) method.
    /// </summary>
    public MethodInfo FieldInfoGetValue =>
        _fieldInfoGetValue ??= GetMethod(FieldInfo, "GetValue", Object);

    #endregion

    #region Cached Constructor References

    private ConstructorInfo? _exceptionCtorString;
    private ConstructorInfo? _argumentOutOfRangeExceptionCtorString;
    private ConstructorInfo? _invalidOperationExceptionCtorString;
    private ConstructorInfo? _dictionaryStringObjectCtor;

    /// <summary>
    /// Gets the Exception(string) constructor.
    /// </summary>
    public ConstructorInfo ExceptionCtorString =>
        _exceptionCtorString ??= GetConstructor(Exception, String);

    /// <summary>
    /// Gets the ArgumentOutOfRangeException(string) constructor.
    /// </summary>
    public ConstructorInfo ArgumentOutOfRangeExceptionCtorString =>
        _argumentOutOfRangeExceptionCtorString ??= GetConstructor(Resolve("System.ArgumentOutOfRangeException"), String);

    /// <summary>
    /// Gets the InvalidOperationException(string) constructor.
    /// </summary>
    public ConstructorInfo InvalidOperationExceptionCtorString =>
        _invalidOperationExceptionCtorString ??= GetConstructor(InvalidOperationException, String);

    /// <summary>
    /// Gets the Dictionary&lt;string, object&gt;() default constructor.
    /// </summary>
    public ConstructorInfo DictionaryStringObjectCtor =>
        _dictionaryStringObjectCtor ??= GetDefaultConstructor(DictionaryStringObject);

    // Additional constructor caches
    private ConstructorInfo? _objectDefaultCtor;
    private ConstructorInfo? _nullableInt32Ctor;
    private ConstructorInfo? _listStringFromEnumerableCtor;
    private ConstructorInfo? _listObjectFromEnumerableCtor;
    private ConstructorInfo? _dictionaryStringObjectNullableCtor;

    /// <summary>
    /// Gets the object() default constructor.
    /// </summary>
    public ConstructorInfo ObjectDefaultCtor =>
        _objectDefaultCtor ??= GetDefaultConstructor(Object);

    /// <summary>
    /// Gets the int?(int) constructor for nullable int.
    /// </summary>
    public ConstructorInfo NullableInt32Ctor =>
        _nullableInt32Ctor ??= GetConstructor(MakeNullable(Int32), Int32);

    /// <summary>
    /// Gets the List&lt;string&gt;(IEnumerable&lt;string&gt;) constructor.
    /// </summary>
    public ConstructorInfo ListStringFromEnumerableCtor =>
        _listStringFromEnumerableCtor ??= GetConstructor(MakeGenericType(ListOpen, String), MakeGenericType(IEnumerableOpen, String));

    /// <summary>
    /// Gets the List&lt;object?&gt;(IEnumerable&lt;object?&gt;) constructor.
    /// </summary>
    public ConstructorInfo ListObjectFromEnumerableCtor =>
        _listObjectFromEnumerableCtor ??= GetConstructor(ListOfObjectNullable, typeof(IEnumerable<object?>));

    /// <summary>
    /// Gets the Dictionary&lt;string, object?&gt;() default constructor.
    /// </summary>
    public ConstructorInfo DictionaryStringObjectNullableCtor =>
        _dictionaryStringObjectNullableCtor ??= GetDefaultConstructor(MakeGenericType(DictionaryOpen, String, Object));

    // SemaphoreSlim constructor
    private ConstructorInfo? _semaphoreSlimCtor;

    /// <summary>
    /// Gets the SemaphoreSlim(int, int) constructor.
    /// </summary>
    public ConstructorInfo SemaphoreSlimCtor =>
        _semaphoreSlimCtor ??= GetConstructor(SemaphoreSlim, Int32, Int32);

    // StringBuilder constructors
    private ConstructorInfo? _stringBuilderDefaultCtor;
    private ConstructorInfo? _stringBuilderStringCtor;
    private ConstructorInfo? _stringBuilderIntCtor;

    /// <summary>
    /// Gets the StringBuilder() default constructor.
    /// </summary>
    public ConstructorInfo StringBuilderDefaultCtor =>
        _stringBuilderDefaultCtor ??= GetDefaultConstructor(StringBuilder);

    /// <summary>
    /// Gets the StringBuilder(string) constructor.
    /// </summary>
    public ConstructorInfo StringBuilderStringCtor =>
        _stringBuilderStringCtor ??= GetConstructor(StringBuilder, String);

    /// <summary>
    /// Gets the StringBuilder(int) constructor (capacity).
    /// </summary>
    public ConstructorInfo StringBuilderIntCtor =>
        _stringBuilderIntCtor ??= GetConstructor(StringBuilder, Int32);

    // List constructors
    private ConstructorInfo? _listObjectNullableDefaultCtor;
    private ConstructorInfo? _listObjectNullableCtor_IEnumerable;

    /// <summary>
    /// Gets the List&lt;object?&gt;() default constructor.
    /// </summary>
    public ConstructorInfo ListObjectNullableDefaultCtor =>
        _listObjectNullableDefaultCtor ??= GetDefaultConstructor(ListOfObjectNullable);

    /// <summary>
    /// Gets the List&lt;object?&gt;(IEnumerable&lt;object?&gt;) constructor.
    /// Used to convert object[] to List&lt;object?&gt; for BuiltInMethod.Call dispatch.
    /// </summary>
    public ConstructorInfo ListObjectNullableCtor_IEnumerable =>
        _listObjectNullableCtor_IEnumerable ??= GetConstructor(ListOfObjectNullable, typeof(IEnumerable<object>));

    #endregion

    #region Additional Cached Method References

    private MethodInfo? _typeGetFieldWithFlags;
    private MethodInfo? _listStringGetItem;
    private MethodInfo? _objectStaticEquals;

    /// <summary>
    /// Gets the Type.GetField(string, BindingFlags) method.
    /// </summary>
    public MethodInfo TypeGetFieldWithFlags =>
        _typeGetFieldWithFlags ??= GetMethod(Type, "GetField", String, BindingFlags);

    /// <summary>
    /// Gets the List&lt;string&gt;.get_Item(int) method (indexer getter).
    /// </summary>
    public MethodInfo ListStringGetItem =>
        _listStringGetItem ??= GetMethod(MakeGenericType(ListOpen, String), "get_Item", Int32);

    /// <summary>
    /// Gets the object.Equals(object, object) static method.
    /// </summary>
    public MethodInfo ObjectStaticEquals =>
        _objectStaticEquals ??= GetMethod(Object, "Equals", Object, Object);

    // Monitor methods
    private MethodInfo? _monitorEnter;
    private MethodInfo? _monitorExit;

    /// <summary>
    /// Gets the Monitor.Enter(object, ref bool) method.
    /// </summary>
    public MethodInfo MonitorEnter =>
        _monitorEnter ??= GetMethod(Monitor, "Enter", Object, Boolean.MakeByRefType());

    /// <summary>
    /// Gets the Monitor.Exit(object) method.
    /// </summary>
    public MethodInfo MonitorExit =>
        _monitorExit ??= GetMethod(Monitor, "Exit", Object);

    // Type methods
    private MethodInfo? _typeGetTypeFromHandle;

    /// <summary>
    /// Gets the Type.GetTypeFromHandle(RuntimeTypeHandle) method.
    /// </summary>
    public MethodInfo TypeGetTypeFromHandle =>
        _typeGetTypeFromHandle ??= GetMethod(Type, "GetTypeFromHandle", RuntimeTypeHandle);

    // Dictionary methods
    private MethodInfo? _dictionaryStringObjectSetItem;
    private MethodInfo? _dictionaryStringObjectNullableTryGetValue;
    private MethodInfo? _dictionaryStringObjectNullableSetItem;

    /// <summary>
    /// Gets the Dictionary&lt;string, object&gt;.set_Item(string, object) method.
    /// </summary>
    public MethodInfo DictionaryStringObjectSetItem =>
        _dictionaryStringObjectSetItem ??= GetMethod(DictionaryStringObject, "set_Item", String, Object);

    /// <summary>
    /// Gets the Dictionary&lt;string, object?&gt;.TryGetValue(string, out object?) method.
    /// </summary>
    public MethodInfo DictionaryStringObjectNullableTryGetValue =>
        _dictionaryStringObjectNullableTryGetValue ??= GetMethod(
            MakeGenericType(DictionaryOpen, String, Object),
            "TryGetValue",
            String,
            Object.MakeByRefType());

    /// <summary>
    /// Gets the Dictionary&lt;string, object?&gt;.set_Item(string, object?) method.
    /// </summary>
    public MethodInfo DictionaryStringObjectNullableSetItem =>
        _dictionaryStringObjectNullableSetItem ??= GetMethod(MakeGenericType(DictionaryOpen, String, Object), "set_Item", String, Object);

    // StringBuilder methods
    private MethodInfo? _stringBuilderToString;

    /// <summary>
    /// Gets the StringBuilder.ToString() method.
    /// </summary>
    public MethodInfo StringBuilderToString =>
        _stringBuilderToString ??= GetMethodNoParams(StringBuilder, "ToString");

    // Additional StringBuilder methods
    private MethodInfo? _stringBuilderAppendInt;

    /// <summary>
    /// Gets the StringBuilder.Append(int) method.
    /// </summary>
    public MethodInfo StringBuilderAppendInt =>
        _stringBuilderAppendInt ??= GetMethod(StringBuilder, "Append", Int32);

    // Task methods
    private MethodInfo? _taskOfObjectGetAwaiter;

    /// <summary>
    /// Gets the Task&lt;object?&gt;.GetAwaiter() method.
    /// </summary>
    public MethodInfo TaskOfObjectGetAwaiter =>
        _taskOfObjectGetAwaiter ??= GetMethodNoParams(TaskOfObject, "GetAwaiter");

    // IAsyncStateMachine methods
    private MethodInfo? _asyncStateMachineSetStateMachine;
    private MethodInfo? _asyncStateMachineMoveNext;

    /// <summary>
    /// Gets the IAsyncStateMachine.SetStateMachine(IAsyncStateMachine) method.
    /// </summary>
    public MethodInfo AsyncStateMachineSetStateMachine =>
        _asyncStateMachineSetStateMachine ??= GetMethod(IAsyncStateMachine, "SetStateMachine", IAsyncStateMachine);

    /// <summary>
    /// Gets the IAsyncStateMachine.MoveNext() method.
    /// </summary>
    public MethodInfo AsyncStateMachineMoveNext =>
        _asyncStateMachineMoveNext ??= GetMethodNoParams(IAsyncStateMachine, "MoveNext");

    // RuntimeInformation methods
    private MethodInfo? _runtimeInformationIsOSPlatform;

    /// <summary>
    /// Gets the RuntimeInformation.IsOSPlatform(OSPlatform) method.
    /// </summary>
    public MethodInfo RuntimeInformationIsOSPlatform =>
        _runtimeInformationIsOSPlatform ??= GetMethod(RuntimeInformation, "IsOSPlatform", OSPlatform);

    // RuntimeHelpers methods
    private MethodInfo? _runtimeHelpersRunClassConstructor;

    /// <summary>
    /// Gets the RuntimeHelpers.RunClassConstructor(RuntimeTypeHandle) method.
    /// </summary>
    public MethodInfo RuntimeHelpersRunClassConstructor =>
        _runtimeHelpersRunClassConstructor ??= GetMethod(RuntimeHelpers, "RunClassConstructor", RuntimeTypeHandle);

    // Stopwatch methods
    private MethodInfo? _stopwatchGetTimestamp;

    /// <summary>
    /// Gets the Stopwatch.GetTimestamp() method.
    /// </summary>
    public MethodInfo StopwatchGetTimestamp =>
        _stopwatchGetTimestamp ??= GetMethodNoParams(Stopwatch, "GetTimestamp");

    // IDisposable methods
    private MethodInfo? _disposableDispose;

    /// <summary>
    /// Gets the IDisposable.Dispose() method.
    /// </summary>
    public MethodInfo DisposableDispose =>
        _disposableDispose ??= GetMethodNoParams(IDisposable, "Dispose");

    // Encoding methods
    private MethodInfo? _encodingGetStringFromBytes;
    private MethodInfo? _encodingGetBytesFromString;

    /// <summary>
    /// Gets the Encoding.GetString(byte[]) method.
    /// </summary>
    public MethodInfo EncodingGetStringFromBytes =>
        _encodingGetStringFromBytes ??= GetMethod(Encoding, "GetString", ByteArray);

    /// <summary>
    /// Gets the Encoding.GetBytes(string) method.
    /// </summary>
    public MethodInfo EncodingGetBytesFromString =>
        _encodingGetBytesFromString ??= GetMethod(Encoding, "GetBytes", String);

    // Type reflection methods
    private MethodInfo? _typeGetMethodWithBindingFlags;
    private MethodInfo? _typeGetMethodByName;

    /// <summary>
    /// Gets the Type.GetMethod(string, BindingFlags) method.
    /// </summary>
    public MethodInfo TypeGetMethodWithBindingFlags =>
        _typeGetMethodWithBindingFlags ??= GetMethod(Type, "GetMethod", String, BindingFlags);

    /// <summary>
    /// Gets the Type.GetMethod(string) method.
    /// </summary>
    public MethodInfo TypeGetMethodByName =>
        _typeGetMethodByName ??= GetMethod(Type, "GetMethod", String);

    private MethodInfo? _typeGetMethod;

    /// <summary>
    /// Gets the Type.GetMethod(string, Type[]) method.
    /// </summary>
    public MethodInfo TypeGetMethod =>
        _typeGetMethod ??= GetMethod(Type, "GetMethod", String, MakeArrayType(Type));

    private MethodInfo? _typeGetProperty;

    /// <summary>
    /// Gets the Type.GetProperty(string) method.
    /// </summary>
    public MethodInfo TypeGetProperty =>
        _typeGetProperty ??= GetMethod(Type, "GetProperty", String);

    // String methods
    private MethodInfo? _stringToLowerInvariant;

    /// <summary>
    /// Gets the string.ToLowerInvariant() method.
    /// </summary>
    public MethodInfo StringToLowerInvariant =>
        _stringToLowerInvariant ??= GetMethodNoParams(String, "ToLowerInvariant");

    // Object methods
    private MethodInfo? _objectGetHashCode;

    /// <summary>
    /// Gets the object.GetHashCode() method.
    /// </summary>
    public MethodInfo ObjectGetHashCode =>
        _objectGetHashCode ??= GetMethodNoParams(Object, "GetHashCode");

    // MethodInfo methods
    private MethodInfo? _methodInfoInvoke;

    /// <summary>
    /// Gets the MethodInfo.Invoke(object, object[]) method.
    /// </summary>
    public MethodInfo MethodInfoInvoke =>
        _methodInfoInvoke ??= GetMethod(MethodInfo, "Invoke", Object, ObjectArray);

    /// <summary>
    /// Gets the MethodBase.Invoke(object, object[]) method (alias for MethodInfoInvoke).
    /// </summary>
    public MethodInfo MethodBaseInvoke => MethodInfoInvoke;

    // Regex methods
    private MethodInfo? _regexMatchString;
    private MethodInfo? _regexMatchStringInt;

    /// <summary>
    /// Gets the Regex.Match(string) method.
    /// </summary>
    public MethodInfo RegexMatchString =>
        _regexMatchString ??= GetMethod(Regex, "Match", String);

    /// <summary>
    /// Gets the Regex.Match(string, int) method.
    /// </summary>
    public MethodInfo RegexMatchStringInt =>
        _regexMatchStringInt ??= GetMethod(Regex, "Match", String, Int32);

    // RandomNumberGenerator methods
    private MethodInfo? _randomNumberGeneratorGetBytes;

    /// <summary>
    /// Gets the RandomNumberGenerator.GetBytes(int) method.
    /// </summary>
    public MethodInfo RandomNumberGeneratorGetBytes =>
        _randomNumberGeneratorGetBytes ??= GetMethod(RandomNumberGenerator, "GetBytes", Int32);

    // List methods
    private MethodInfo? _listObjectAddRange;
    private MethodInfo? _listByteToArray;

    /// <summary>
    /// Gets the List&lt;object?&gt;.AddRange(IEnumerable&lt;object?&gt;) method.
    /// </summary>
    public MethodInfo ListObjectAddRange =>
        _listObjectAddRange ??= GetMethod(ListOfObjectNullable, "AddRange", typeof(IEnumerable<object?>));

    /// <summary>
    /// Gets the List&lt;byte&gt;.ToArray() method.
    /// </summary>
    public MethodInfo ListByteToArray =>
        _listByteToArray ??= GetMethodNoParams(ListOfByte, "ToArray");

    // Task<object?[]> methods
    private MethodInfo? _taskOfObjectArrayGetAwaiter;

    /// <summary>
    /// Gets the Task&lt;object?[]&gt;.GetAwaiter() method.
    /// </summary>
    public MethodInfo TaskOfObjectArrayGetAwaiter =>
        _taskOfObjectArrayGetAwaiter ??= GetMethodNoParams(TaskOfObjectArray, "GetAwaiter");

    // List<byte> methods and constructors
    private MethodInfo? _listByteAddRange;
    private ConstructorInfo? _listByteDefaultCtor;

    /// <summary>
    /// Gets the List&lt;byte&gt;.AddRange(IEnumerable&lt;byte&gt;) method.
    /// </summary>
    public MethodInfo ListByteAddRange =>
        _listByteAddRange ??= GetMethod(ListOfByte, "AddRange", IEnumerableOfByte);

    /// <summary>
    /// Gets the List&lt;byte&gt;() default constructor.
    /// </summary>
    public ConstructorInfo ListByteDefaultCtor =>
        _listByteDefaultCtor ??= GetDefaultConstructor(ListOfByte);

    // Environment methods
    private MethodInfo? _environmentGetFolderPath;

    /// <summary>
    /// Gets the Environment.GetFolderPath(SpecialFolder) method.
    /// </summary>
    public MethodInfo EnvironmentGetFolderPath =>
        _environmentGetFolderPath ??= GetMethod(Environment, "GetFolderPath", typeof(Environment.SpecialFolder));

    // Double methods
    private MethodInfo? _doubleToStringWithFormat;
    private MethodInfo? _doubleIsPositiveInfinity;

    /// <summary>
    /// Gets the double.ToString(IFormatProvider) method.
    /// </summary>
    public MethodInfo DoubleToStringWithFormat =>
        _doubleToStringWithFormat ??= GetMethod(Double, "ToString", typeof(IFormatProvider));

    /// <summary>
    /// Gets the double.IsPositiveInfinity(double) method.
    /// </summary>
    public MethodInfo DoubleIsPositiveInfinity =>
        _doubleIsPositiveInfinity ??= GetMethod(Double, "IsPositiveInfinity", Double);

    // Dictionary<object, object> methods
    private MethodInfo? _dictionaryObjectObjectTryGetValue;
    private MethodInfo? _dictionaryObjectObjectSetItem;

    /// <summary>
    /// Gets the Dictionary&lt;object, object&gt;.TryGetValue method.
    /// </summary>
    public MethodInfo DictionaryObjectObjectTryGetValue =>
        _dictionaryObjectObjectTryGetValue ??= GetMethod(
            DictionaryObjectObject,
            "TryGetValue",
            Object,
            Object.MakeByRefType());

    /// <summary>
    /// Gets the Dictionary&lt;object, object&gt;.set_Item method.
    /// </summary>
    public MethodInfo DictionaryObjectObjectSetItem =>
        _dictionaryObjectObjectSetItem ??= GetMethod(DictionaryObjectObject, "set_Item", Object, Object);

    // Delegate methods
    private MethodInfo? _delegateDynamicInvoke;

    /// <summary>
    /// Gets the Delegate.DynamicInvoke(object[]) method.
    /// </summary>
    public MethodInfo DelegateDynamicInvoke =>
        _delegateDynamicInvoke ??= GetMethod(Delegate, "DynamicInvoke", ObjectArray);

    // Convert methods
    private MethodInfo? _convertToStringFromObject;

    /// <summary>
    /// Gets the Convert.ToString(object) method.
    /// </summary>
    public MethodInfo ConvertToStringFromObject =>
        _convertToStringFromObject ??= GetMethod(Convert, "ToString", Object);

    // Char methods
    private MethodInfo? _charIsLowSurrogate;

    /// <summary>
    /// Gets the char.IsLowSurrogate(char) method.
    /// </summary>
    public MethodInfo CharIsLowSurrogate =>
        _charIsLowSurrogate ??= GetMethod(Char, "IsLowSurrogate", Char);

    // AsyncLocal<int> constructor
    private ConstructorInfo? _asyncLocalIntCtor;

    /// <summary>
    /// Gets the AsyncLocal&lt;int&gt;() default constructor.
    /// </summary>
    public ConstructorInfo AsyncLocalIntCtor =>
        _asyncLocalIntCtor ??= GetDefaultConstructor(typeof(AsyncLocal<int>));

    // ArgumentException constructor
    private ConstructorInfo? _argumentExceptionCtorString;

    /// <summary>
    /// Gets the ArgumentException(string) constructor.
    /// </summary>
    public ConstructorInfo ArgumentExceptionCtorString =>
        _argumentExceptionCtorString ??= GetConstructor(ArgumentException, String);

    #endregion

    #region Method Resolution

    /// <summary>
    /// Gets a method from a type with the specified parameter types.
    /// </summary>
    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2080",
        Justification = EmitMetadataLookupJustification)]
    public MethodInfo GetMethod(Type type, string name, params Type[] parameterTypes)
    {
        ArgumentNullException.ThrowIfNull(parameterTypes);
        parameterTypes = parameterTypes.Length == 0 ? Type.EmptyTypes : (Type[])parameterTypes.Clone();
        if (!IsCacheableMetadataType(type))
        {
            var emittedCache = _emittedTypeCaches.GetValue(
                type,
                static _ => new EmittedTypeMetadataCache());
            return emittedCache.Methods.GetOrAdd(
                (name, parameterTypes),
                static (key, emittedType) =>
                    GetRequiredMethod(emittedType, key.Item1, key.Item2),
                type);
        }

        if (parameterTypes.Any(parameterType => !IsCacheableMetadataType(parameterType)))
        {
            return GetRequiredMethod(type, name, parameterTypes);
        }

        var key = (type, name, parameterTypes);
        return _methodCache.GetOrAdd(
            key,
            static k => GetRequiredMethod(k.Item1, k.Item2, k.Item3));
    }

    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2070",
        Justification = EmitMetadataLookupJustification)]
    private static MethodInfo GetRequiredMethod(Type type, string name, Type[] parameterTypes)
    {
        var method = type.GetMethod(name, parameterTypes);
        if (method == null)
            throw new CompileException($"Could not find method {type.FullName}.{name}({string.Join(", ", parameterTypes.Select(t => t.FullName))})");
        return method;
    }

    /// <summary>
    /// Gets a method from a type by name only (for methods without overloads).
    /// WARNING: This will throw AmbiguousMatchException for overloaded methods.
    /// Use GetMethodNoParams() for parameterless methods that have overloads.
    /// </summary>
    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2070",
        Justification = EmitMetadataLookupJustification)]
    public MethodInfo GetMethod(Type type, string name)
    {
        var method = type.GetMethod(name);
        if (method == null)
            throw new CompileException($"Could not find method {type.FullName}.{name}");
        return method;
    }

    /// <summary>
    /// Attempts to get a method from a type by name only.
    /// Use this only where absence is an expected compiler metadata outcome.
    /// </summary>
    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2070",
        Justification = EmitMetadataLookupJustification)]
    public MethodInfo? TryGetMethod(Type type, string name)
    {
        return type.GetMethod(name);
    }

    /// <summary>
    /// Attempts to get a method from a type with the specified parameter types.
    /// Use this only where absence is an expected compiler metadata outcome.
    /// </summary>
    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2070",
        Justification = EmitMetadataLookupJustification)]
    public MethodInfo? TryGetMethod(Type type, string name, params Type[] parameterTypes)
    {
        return type.GetMethod(name, parameterTypes);
    }

    /// <summary>
    /// Gets a method from a type by name using explicit binding flags.
    /// </summary>
    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2070",
        Justification = EmitMetadataLookupJustification)]
    public MethodInfo GetMethod(Type type, string name, BindingFlags bindingFlags)
    {
        var method = type.GetMethod(name, bindingFlags);
        if (method == null)
            throw new CompileException($"Could not find method {type.FullName}.{name}");
        return method;
    }

    /// <summary>
    /// Gets a method from a type by name, binding flags, and parameter types.
    /// </summary>
    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2070",
        Justification = EmitMetadataLookupJustification)]
    public MethodInfo GetMethod(
        Type type,
        string name,
        BindingFlags bindingFlags,
        params Type[] parameterTypes)
    {
        var method = type.GetMethod(name, bindingFlags, parameterTypes);
        if (method == null)
            throw new CompileException($"Could not find method {type.FullName}.{name}({string.Join(", ", parameterTypes.Select(t => t.FullName))})");
        return method;
    }

    /// <summary>
    /// Gets implemented interfaces for validating emitted type contracts.
    /// </summary>
    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2070",
        Justification = EmitMetadataLookupJustification)]
    public Type[] GetInterfaces(Type type)
    {
        return type.GetInterfaces();
    }

    /// <summary>Reads registered owner property metadata for serialization, never invoking its getters.</summary>
    [UnconditionalSuppressMessage("Trimming", "IL2070", Justification = EmitMetadataLookupJustification)]
    internal PropertyInfo[] GetProperties(Type type, BindingFlags bindingFlags) => type.GetProperties(bindingFlags);

    /// <summary>
    /// Gets all public methods from a type.
    /// </summary>
    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2070",
        Justification = EmitMetadataLookupJustification)]
    public MethodInfo[] GetMethods(Type type)
    {
        return type.GetMethods();
    }

    /// <summary>
    /// Gets all methods from a type using explicit binding flags.
    /// </summary>
    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2070",
        Justification = EmitMetadataLookupJustification)]
    public MethodInfo[] GetMethods(Type type, BindingFlags bindingFlags)
    {
        return type.GetMethods(bindingFlags);
    }

    /// <summary>Reads completed builder metadata for serialization, never trimmed runtime types.</summary>
    [UnconditionalSuppressMessage("Trimming", "IL2070",
        Justification = "The input is a completed TypeBuilder from this compiler's output. Its live emitted metadata is not subject to trimming; only member names are serialized into a guest presence table.")]
    internal (FieldInfo[] Fields, PropertyInfo[] Properties) GetDeclaredStaticMetadata(TypeBuilder owner)
    {
        if (!owner.IsCreated()) throw new InvalidOperationException("Emitted static metadata is incomplete.");
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Public |
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.DeclaredOnly;
        // Public-only persisted-builder lookup can omit mixed-visibility
        // properties that the loaded runtime binder includes.
        return (owner.GetFields(flags), owner.GetProperties(flags | System.Reflection.BindingFlags.NonPublic));
    }

    /// <summary>
    /// Gets a parameterless method from a type. Safe to use for overloaded methods.
    /// </summary>
    public MethodInfo GetMethodNoParams(Type type, string name)
    {
        return GetMethod(type, name, EmptyTypes);
    }

    /// <summary>
    /// Gets a property from a type by name.
    /// </summary>
    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2080",
        Justification = EmitMetadataLookupJustification)]
    public PropertyInfo GetProperty(Type type, string name)
    {
        if (!IsCacheableMetadataType(type))
        {
            var emittedCache = _emittedTypeCaches.GetValue(
                type,
                static _ => new EmittedTypeMetadataCache());
            return emittedCache.Properties.GetOrAdd(
                name,
                static (propertyName, emittedType) => GetRequiredProperty(emittedType, propertyName),
                type);
        }

        var key = (type, name);
        return _propertyCache.GetOrAdd(
            key,
            static k => GetRequiredProperty(k.Item1, k.Item2));
    }

    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2070",
        Justification = EmitMetadataLookupJustification)]
    private static PropertyInfo GetRequiredProperty(Type type, string name)
    {
        var property = type.GetProperty(name);
        if (property == null)
            throw new CompileException($"Could not find property {type.FullName}.{name}");
        return property;
    }

    /// <summary>
    /// Attempts to get a property from a type by name.
    /// Use this only where absence is an expected compiler metadata outcome.
    /// </summary>
    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2070",
        Justification = EmitMetadataLookupJustification)]
    public PropertyInfo? TryGetProperty(Type type, string name)
    {
        return type.GetProperty(name);
    }

    /// <summary>
    /// Gets a property from a type by name using explicit binding flags.
    /// </summary>
    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2070",
        Justification = EmitMetadataLookupJustification)]
    public PropertyInfo GetProperty(Type type, string name, BindingFlags bindingFlags)
    {
        var property = type.GetProperty(name, bindingFlags);
        if (property == null)
            throw new CompileException($"Could not find property {type.FullName}.{name}");
        return property;
    }

    /// <summary>
    /// Gets the getter method for a property from a type by name.
    /// </summary>
    public MethodInfo GetPropertyGetter(Type type, string name)
    {
        var property = GetProperty(type, name);
        var getter = property.GetGetMethod();
        if (getter == null)
            throw new CompileException($"Property {type.FullName}.{name} does not have a getter");
        return getter;
    }

    /// <summary>
    /// Gets the setter method for a property from a type by name.
    /// </summary>
    public MethodInfo GetPropertySetter(Type type, string name)
    {
        var property = GetProperty(type, name);
        var setter = property.GetSetMethod();
        if (setter == null)
            throw new CompileException($"Property {type.FullName}.{name} does not have a setter");
        return setter;
    }

    /// <summary>
    /// Gets a constructor from a type with the specified parameter types.
    /// </summary>
    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2080",
        Justification = EmitMetadataLookupJustification)]
    public ConstructorInfo GetConstructor(Type type, params Type[] parameterTypes)
    {
        ArgumentNullException.ThrowIfNull(parameterTypes);
        parameterTypes = parameterTypes.Length == 0 ? Type.EmptyTypes : (Type[])parameterTypes.Clone();
        if (!IsCacheableMetadataType(type))
        {
            var emittedCache = _emittedTypeCaches.GetValue(
                type,
                static _ => new EmittedTypeMetadataCache());
            return emittedCache.Constructors.GetOrAdd(
                parameterTypes,
                static (parameters, emittedType) => GetRequiredConstructor(emittedType, parameters),
                type);
        }

        if (parameterTypes.Any(parameterType => !IsCacheableMetadataType(parameterType)))
        {
            return GetRequiredConstructor(type, parameterTypes);
        }

        var key = (type, parameterTypes);
        return _ctorCache.GetOrAdd(
            key,
            static k => GetRequiredConstructor(k.Item1, k.Item2));
    }

    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2070",
        Justification = EmitMetadataLookupJustification)]
    private static ConstructorInfo GetRequiredConstructor(Type type, Type[] parameterTypes)
    {
        var constructor = type.GetConstructor(parameterTypes);
        if (constructor == null)
            throw new CompileException($"Could not find constructor {type.FullName}({string.Join(", ", parameterTypes.Select(t => t.FullName))})");
        return constructor;
    }

    /// <summary>
    /// Attempts to get a constructor from a type with the specified parameter types.
    /// Use this only where absence is an expected compiler metadata outcome.
    /// </summary>
    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2070",
        Justification = EmitMetadataLookupJustification)]
    public ConstructorInfo? TryGetConstructor(Type type, params Type[] parameterTypes)
    {
        return type.GetConstructor(parameterTypes);
    }

    /// <summary>
    /// Gets the parameterless constructor for a type.
    /// </summary>
    public ConstructorInfo GetDefaultConstructor(Type type)
    {
        return GetConstructor(type, Type.EmptyTypes);
    }

    /// <summary>
    /// Gets all public constructors from a type.
    /// </summary>
    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2070",
        Justification = EmitMetadataLookupJustification)]
    public ConstructorInfo[] GetConstructors(Type type)
    {
        return type.GetConstructors();
    }

    /// <summary>
    /// Gets a field from a type by name.
    /// </summary>
    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2070",
        Justification = EmitMetadataLookupJustification)]
    public FieldInfo GetField(Type type, string name)
    {
        var field = type.GetField(name, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Instance);
        if (field == null)
            throw new CompileException($"Could not find field {type.FullName}.{name}");
        return field;
    }

    #endregion

    #region Type Comparison

    /// <summary>
    /// Checks if a type is equivalent to System.Object.
    /// </summary>
    public bool IsObject(Type type) => type == Object || type.FullName == "System.Object";

    /// <summary>
    /// Checks if a type is equivalent to System.String.
    /// </summary>
    public bool IsString(Type type) => type == String || type.FullName == "System.String";

    /// <summary>
    /// Checks if a type is equivalent to System.Double.
    /// </summary>
    public bool IsDouble(Type type) => type == Double || type.FullName == "System.Double";

    /// <summary>
    /// Checks if a type is equivalent to System.Boolean.
    /// </summary>
    public bool IsBoolean(Type type) => type == Boolean || type.FullName == "System.Boolean";

    /// <summary>
    /// Checks if a type is equivalent to System.Void.
    /// </summary>
    public bool IsVoid(Type type) => type == Void || type.FullName == "System.Void";

    #endregion

    #region Empty Types Helper

    /// <summary>
    /// Gets an empty Type array (equivalent to Type.EmptyTypes).
    /// </summary>
    public Type[] EmptyTypes => Type.EmptyTypes;

    #endregion
}
