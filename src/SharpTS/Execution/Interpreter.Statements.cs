using SharpTS.Modules;
using SharpTS.Modules.Stdlib;
using SharpTS.Compilation;
using SharpTS.Parsing;
using SharpTS.Parsing.Visitors;
using SharpTS.Runtime;
using SharpTS.Runtime.BuiltIns;
using SharpTS.Runtime.BuiltIns.Modules;
using SharpTS.Runtime.BuiltIns.Modules.Interpreter;
using SharpTS.Runtime.DotNet;
using SharpTS.Runtime.Exceptions;
using SharpTS.Runtime.Types;
using SharpTS.TypeSystem;
using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading;

namespace SharpTS.Execution;

// Note: This file uses InterpreterException for runtime errors

public partial class Interpreter
{
    /// <summary>
    /// Tracks resources declared with 'using' for automatic disposal at scope exit.
    /// </summary>
    internal sealed class UsingTracker(Interpreter interpreter)
    {
        private readonly Interpreter _interpreter = interpreter;
        private List<(object? Resource, ISharpTSCallable? Method, bool IsAsync, bool AwaitResult)>? _resources;

        public void Add(object? resource, bool isAsync)
        {
            var (method, awaitResult) = _interpreter.AcquireUsingDisposeMethod(resource, isAsync);
            (_resources ??= []).Add((resource, method, isAsync, awaitResult));
        }

        public bool HasResources => _resources is { Count: > 0 };

        /// <summary>
        /// Disposes all resources in reverse order, aggregating errors via SuppressedError.
        /// </summary>
        /// <returns>The pending completion, updated only when cleanup fails.</returns>
        public ExecutionResult DisposeAll(ExecutionResult completion)
        {
            if (_resources is null) return completion;
            var resources = _resources.ToArray();
            _resources.Clear();
            for (int i = resources.Length - 1; i >= 0; i--)
            {
                var (resource, method, isAsync, awaitResult) = resources[i];
                try
                {
                    _interpreter.DisposeResource(resource, method, isAsync, awaitResult);
                }
                catch (Runtime.Exceptions.WorkerTerminatedException) { throw; }
                catch (Exception disposalError)
                {
                    completion = _interpreter.CombineUsingDisposalFailure(completion, disposalError);
                }
            }
            return completion;
        }

        public async ValueTask<ExecutionResult> DisposeAllAsync(ExecutionResult completion)
        {
            if (_resources is null) return completion;
            var resources = _resources.ToArray();
            _resources.Clear();
            for (int index = resources.Length - 1; index >= 0; index--)
            {
                var (resource, method, isAsync, awaitResult) = resources[index];
                try
                {
                    await _interpreter.DisposeResourceAsync(resource, method, isAsync, awaitResult);
                }
                catch (Runtime.Exceptions.WorkerTerminatedException) { throw; }
                catch (Exception exception)
                {
                    completion = _interpreter.CombineUsingDisposalFailure(completion, exception);
                }
            }
            return completion;
        }
    }

    /// <summary>
    /// Executes an enum declaration, creating a runtime enum object with its members.
    /// </summary>
    /// <param name="enumStmt">The enum statement AST node.</param>
    /// <remarks>
    /// Supports numeric enums (auto-incrementing), string enums, and heterogeneous enums.
    /// Numeric enums support reverse mapping (value to name lookup).
    /// Const enums use ConstEnumValues which does not support reverse mapping.
    /// </remarks>
    /// <seealso href="https://www.typescriptlang.org/docs/handbook/enums.html">TypeScript Enums</seealso>
    private void ExecuteEnumDeclaration(Stmt.Enum enumStmt)
    {
        Dictionary<string, object>? constMembers = enumStmt.IsConst ? [] : null;
        var initializerScope = enumStmt.IsConst ? null : new RuntimeEnvironment(_environment);
        var runtimeEnum = enumStmt.IsConst ? null : new SharpTSEnum(enumStmt.Name.Lexeme, [], EnumKind.Numeric);
        if (runtimeEnum is not null)
            _environment.Define(enumStmt.Name.Lexeme, runtimeEnum);
        double? currentNumericValue = null;
        bool hasNumeric = false;
        bool hasString = false;

        foreach (var member in enumStmt.Members)
        {
            object? value = member.Value switch
            {
                null => currentNumericValue ?? 0,
                Expr.Literal literal => Evaluate(literal),
                var expression when _typeMap?.GetConstantEnumInitializer(expression) is { } constant => constant,
                var expression when constMembers is not null =>
                    EvaluateConstEnumExpression(expression, constMembers, enumStmt.Name.Lexeme),
                var expression => EvaluateEnumInitializer(expression, initializerScope!)
            };

            if (value is double number)
            {
                currentNumericValue = number + 1;
                hasNumeric = true;
            }
            else if (value is string)
                hasString = true;
            else
                continue;

            if (runtimeEnum is not null)
            {
                runtimeEnum.AddMember(member.Name.Lexeme, value);
                initializerScope!.Define(member.Name.Lexeme, value);
            }
            else
                constMembers![member.Name.Lexeme] = value;
        }

        if (enumStmt.IsConst)
        {
            // Const enums use a simpler wrapper without reverse mapping support
            _environment.Define(enumStmt.Name.Lexeme, new ConstEnumValues(enumStmt.Name.Lexeme, constMembers!));
        }
        else
        {
            runtimeEnum!.Kind = (hasNumeric, hasString) switch
            {
                (true, false) => EnumKind.Numeric,
                (false, true) => EnumKind.String,
                (true, true) => EnumKind.Heterogeneous,
                _ => EnumKind.Numeric
            };
        }
    }

    private object? EvaluateEnumInitializer(Expr initializer, RuntimeEnvironment scope)
    {
        using (PushScope(scope)) return Evaluate(initializer);
    }

    /// <summary>
    /// Evaluates a constant expression for const enum members via the shared
    /// <see cref="ConstEnumExpressionEvaluator"/>, surfacing failures as InterpreterExceptions.
    /// </summary>
    private static object EvaluateConstEnumExpression(Expr expr, Dictionary<string, object> resolvedMembers, string enumName)
    {
        return ConstEnumExpressionEvaluator.Evaluate(expr, resolvedMembers, enumName,
            static e => new InterpreterException(e.Message));
    }

    /// <summary>
    /// Executes a block of statements within a given environment scope.
    /// Handles 'using' declarations with automatic disposal at scope exit.
    /// </summary>
    /// <param name="statements">The list of statements to execute.</param>
    /// <param name="environment">The runtime environment for this block's scope.</param>
    /// <remarks>
    /// Temporarily switches to the provided environment, executes all statements,
    /// then restores the previous environment. Uses try/finally to ensure disposal
    /// of 'using' resources even on abrupt completion. SuppressedError is used when
    /// both the block and disposal throw errors.
    /// </remarks>
    /// <seealso href="https://www.typescriptlang.org/docs/handbook/variable-declarations.html#block-scoping">TypeScript Block Scoping</seealso>
    public ExecutionResult ExecuteBlock(List<Stmt> statements, RuntimeEnvironment environment)
        => ExecuteBlock(statements, environment, prepareDeclarations: true);

    private ExecutionResult ExecuteBlock(List<Stmt> statements, RuntimeEnvironment environment, bool prepareDeclarations)
    {
        var previousUsingScope = (environment.OwnsUsingScope, environment.UsingTracker);
        environment.OwnsUsingScope = true;
        environment.UsingTracker = null;

        ExecutionResult blockResult = ExecutionResult.Success();

        try
        {
            using (PushScope(environment))
            {
                if (prepareDeclarations)
                {
                    ReserveLexicalDeclarations(statements);
                    HoistFunctionDeclarations(statements);
                }

                foreach (Stmt statement in statements)
                {
                    // Check vm timeout token before each statement in a block
                    ThrowIfExecutionCancelled();

                    blockResult = Execute(statement).UpdateEmpty(blockResult);
                    if (blockResult.IsAbrupt) break;
                }
            }
        }
        catch (GeneratorReturnException grex)
        {
            // A generator.return(v) abrupt completion injected at a yield point reached this
            // block with no enclosing try. Settle it as a Return so resources are still
            // disposed and the value flows out to the generator body (ECMA-262 §27.5.3.4).
            // It is not a guest throw, so leave pendingError null.
            blockResult = ExecutionResult.Return(RuntimeValue.FromBoxed(grex.Value));
        }
        catch (Runtime.Exceptions.WorkerTerminatedException)
        {
            // worker.terminate() abort — not a guest throw and not catchable; re-throw ahead of
            // the generic handler so it unwinds the worker thread to its host loop.
            throw;
        }
        catch (Exception ex)
        {
            // Capture host exceptions as pending errors. A re-caught ThrowException is a guest
            // throw crossing back through this frame — preserve its guest origin so a downstream
            // catch still binds it verbatim rather than re-typing it (cross-boundary #694).
            bool isGuestThrow = ex is ThrowException;
            blockResult = ExecutionResult.Throw(TranslateException(ex), fromGuestThrow: isGuestThrow);
        }
        finally
        {
            var tracker = environment.UsingTracker;
            (environment.OwnsUsingScope, environment.UsingTracker) = previousUsingScope;
            if (tracker is { HasResources: true })
            {
                blockResult = tracker.DisposeAll(blockResult);
            }
        }

        return blockResult;
    }

    private static IEnumerable<Token> ScopeLexicalNames(IEnumerable<Stmt> statements) =>
        LexicalDeclarationBindings.Collect(statements).Concat(
            statements.OfType<Stmt.Class>().Where(declaration => !declaration.IsDeclare).Select(declaration => declaration.Name));

    // Script entry points materialize their slots in source order. Eval needs the
    // declaration names from the start without changing ordinary identifier reads.
    private void RecordScriptLexicals(IEnumerable<Stmt> statements)
    {
        foreach (var name in ScopeLexicalNames(statements))
            _environment.RecordVariableScopeLexical(name.Lexeme);
    }

    private void ReserveLexicalDeclarations(IEnumerable<Stmt> statements)
    {
        if (statements is List<Stmt> list)
        {
            // Function and loop bodies execute the same declarations repeatedly.
            // The syntax already carries their names, including desugared sequences.
            ReserveList(list);
            foreach (var statement in list)
                if (statement is Stmt.Class { IsDeclare: false } declaration)
                    Reserve(declaration.Name);
            return;
        }

        foreach (var name in ScopeLexicalNames(statements))
            Reserve(name);

        void ReserveList(List<Stmt> body)
        {
            foreach (var statement in body)
            {
                if (LexicalDeclarationBindings.SingleBinding(statement) is { } name)
                    Reserve(name);
                else if (statement is Stmt.Sequence sequence)
                    ReserveList(sequence.Statements);
                else if (statement is Stmt.Using or Stmt.Export)
                    foreach (var binding in LexicalDeclarationBindings.Collect(statement))
                        Reserve(binding);
            }
        }

        void Reserve(Token name)
        {
            if (name.IsGeneratedTemporary && _environment.VmLexicalBindings is not null) return;
            _environment.ReserveLexical(name.Lexeme);
        }
    }

    /// <summary>
    /// Executes a labeled statement, resolving break/continue that target this label.
    /// </summary>
    /// <param name="labeledStmt">The labeled statement AST node.</param>
    /// <remarks>
    /// When the label directly wraps an iteration statement, the label is handed to the loop so a
    /// <c>continue &lt;label&gt;</c> runs the loop's own step (increment / re-test / advance) rather
    /// than restarting it — restarting a <c>for</c> would re-run its initializer forever (#558).
    /// Chained labels (<c>a: b: for …</c>) all attach to the same loop. For a non-loop labeled
    /// statement (a block, etc.) only <c>break &lt;label&gt;</c> is meaningful.
    /// </remarks>
    private ExecutionResult ExecuteLabeledStatement(Stmt.LabeledStatement labeledStmt)
    {
        // Flatten a chain of labels (a: b: stmt) down to the statement they wrap.
        List<string> labels = [];
        Stmt inner = labeledStmt;
        while (inner is Stmt.LabeledStatement ls)
        {
            labels.Add(ls.Label.Lexeme);
            inner = ls.Statement;
        }

        bool isLoop = inner is Stmt.While or Stmt.DoWhile or Stmt.For or Stmt.ForOf or Stmt.ForIn;

        if (isLoop)
        {
            // Park the labels for the loop; it drains them at entry and handles a matching
            // continue/break itself. Restore on the way out so an undrained label can't leak
            // into a sibling loop (defensive — the loop normally consumes them all).
            int baseCount = _pendingLoopLabels.Count;
            _pendingLoopLabels.AddRange(labels);
            ExecutionResult result;
            try
            {
                result = Execute(inner);
            }
            finally
            {
                if (_pendingLoopLabels.Count > baseCount)
                    _pendingLoopLabels.RemoveRange(baseCount, _pendingLoopLabels.Count - baseCount);
            }
            // The loop absorbs continue/break for its labels; guard a matching break defensively.
            if (result.Type == ExecutionResult.ResultType.Break &&
                result.TargetLabel != null && labels.Contains(result.TargetLabel))
                return ExecutionResult.Success().UpdateEmpty(result);
            return result;
        }

        // Non-loop labeled statement: only `break <label>` is meaningful.
        var r = Execute(inner);
        if (r.Type == ExecutionResult.ResultType.Break &&
            r.TargetLabel != null && labels.Contains(r.TargetLabel))
            return ExecutionResult.Success().UpdateEmpty(r);
        return r;
    }

    /// <summary>
    /// Core implementation for executing switch statements, shared between sync and async paths.
    /// </summary>
    /// <param name="ctx">The evaluation context for evaluating case values and executing statements.</param>
    /// <param name="switchStmt">The switch statement AST node.</param>
    /// <returns>A ValueTask containing the execution result.</returns>
    private async ValueTask<ExecutionResult> ExecuteSwitchCore(IEvaluationContext ctx, Stmt.Switch switchStmt)
    {
        var completion = ExecutionResult.Success(RuntimeValue.Undefined);
        object? subject = (await ctx.EvaluateExprAsync(switchStmt.Subject)).ToObject();
        using var scope = EnterSwitchScope(switchStmt);
        int selected = -1;
        int defaultIndex = -1;

        for (int i = 0; i < switchStmt.Clauses.Count; i++)
        {
            var clause = switchStmt.Clauses[i];
            if (clause.Value is null)
            {
                defaultIndex = i;
                continue;
            }
            object? caseValue = (await ctx.EvaluateExprAsync(clause.Value)).ToObject();
            if (IsStrictEqual(subject, caseValue))
            {
                selected = i;
                break;
            }
        }

        if (selected < 0) selected = defaultIndex;
        for (int i = selected; i >= 0 && i < switchStmt.Clauses.Count; i++)
        {
            foreach (var stmt in switchStmt.Clauses[i].Body)
            {
                var result = (await ctx.ExecuteStmtAsync(stmt)).UpdateEmpty(completion);
                completion = ExecutionResult.Success(result.Value);
                if (result.Type == ExecutionResult.ResultType.Break && result.TargetLabel == null) return completion;
                if (result.IsAbrupt) return result;
            }
        }

        return completion;
    }

    /// <summary>
    /// Executes a switch statement with case matching and fall-through semantics.
    /// Pure sync implementation that avoids async overhead.
    /// </summary>
    /// <param name="switchStmt">The switch statement AST node.</param>
    /// <remarks>
    /// Implements JavaScript/TypeScript switch semantics including fall-through behavior
    /// and default case handling. Break statements surface as <see cref="ExecutionResult"/> signals.
    /// </remarks>
    /// <seealso href="https://developer.mozilla.org/en-US/docs/Web/JavaScript/Reference/Statements/switch">MDN switch Statement</seealso>
    private ExecutionResult ExecuteSwitch(Stmt.Switch switchStmt)
    {
        var completion = ExecutionResult.Success(RuntimeValue.Undefined);
        object? subject = Evaluate(switchStmt.Subject);
        using var scope = EnterSwitchScope(switchStmt);
        int selected = -1;
        int defaultIndex = -1;

        for (int i = 0; i < switchStmt.Clauses.Count; i++)
        {
            var clause = switchStmt.Clauses[i];
            if (clause.Value is null)
            {
                defaultIndex = i;
                continue;
            }
            object? caseValue = Evaluate(clause.Value);
            if (IsStrictEqual(subject, caseValue))
            {
                selected = i;
                break;
            }
        }

        if (selected < 0) selected = defaultIndex;
        for (int i = selected; i >= 0 && i < switchStmt.Clauses.Count; i++)
        {
            foreach (var stmt in switchStmt.Clauses[i].Body)
            {
                var result = Execute(stmt).UpdateEmpty(completion);
                completion = ExecutionResult.Success(result.Value);
                if (result.Type == ExecutionResult.ResultType.Break && result.TargetLabel == null) return completion;
                if (result.IsAbrupt) return result;
            }
        }

        return completion;
    }

    private ScopedEnvironment EnterSwitchScope(Stmt.Switch statement)
    {
        var scope = PushScope(new RuntimeEnvironment(_environment)
        {
            VarDeclarationTarget = _environment.VarDeclarationTarget ?? _environment
        });
        try
        {
            var statements = statement.Clauses.SelectMany(clause => clause.Body);
            ReserveLexicalDeclarations(statements);
            HoistFunctionDeclarations(statements);
            return scope;
        }
        catch
        {
            scope.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Core implementation for executing try/catch/finally, shared between sync and async paths.
    /// </summary>
    /// <param name="ctx">The evaluation context for executing statements.</param>
    /// <param name="tryCatch">The try/catch statement AST node.</param>
    /// <returns>A ValueTask containing the execution result.</returns>
    private async ValueTask<ExecutionResult> ExecuteTryCatchCore(IEvaluationContext ctx, Stmt.TryCatch tryCatch)
    {
        ExecutionResult pendingResult = ExecutionResult.Success();
        bool exceptionHandled = false;

        try
        {
            pendingResult = await ExecuteHandlerBlockCore(ctx, tryCatch.TryBlock);
            if (pendingResult.Type == ExecutionResult.ResultType.Throw)
            {
                (exceptionHandled, pendingResult) = await HandleCatchBlockCore(
                    ctx, tryCatch, pendingResult.Value, fromHostException: !pendingResult.FromGuestThrow);
            }
        }
        catch (GeneratorReturnException grex)
        {
            // An injected generator return bypasses catch, but still runs finally.
            pendingResult = ExecutionResult.Return(RuntimeValue.FromBoxed(grex.Value));
        }
        catch (Runtime.Exceptions.WorkerTerminatedException)
        {
            // worker.terminate() abort — not catchable by guest code; re-throw ahead of the
            // generic handler so it unwinds the worker thread.
            throw;
        }
        catch (Exception ex)
        {
            // A re-caught ThrowException is a genuine guest throw crossing back through a host
            // frame (callback / interop / Promise executor) — bind it verbatim and keep its guest
            // origin. Only a true host C# exception is host-translated and re-typed at the catch
            // binding (#694), so derive fromHostException from the exception kind.
            bool isGuestThrow = ex is ThrowException;
            RuntimeValue errorValue = RuntimeValue.FromBoxed(TranslateException(ex));
            pendingResult = ExecutionResult.Throw(errorValue, fromGuestThrow: isGuestThrow);
            (exceptionHandled, pendingResult) = await HandleCatchBlockCore(
                ctx, tryCatch, errorValue, fromHostException: !isGuestThrow);
        }

        // Always execute finally
        if (tryCatch.FinallyBlock != null)
        {
            var finallyResult = await ExecuteHandlerBlockCore(ctx, tryCatch.FinallyBlock);
            if (finallyResult.IsAbrupt)
            {
                // Finally block overrides previous jump/throw
                return finallyResult.UpdateEmpty(ExecutionResult.Success(RuntimeValue.Undefined));
            }
        }

        if (pendingResult.Type == ExecutionResult.ResultType.Throw && !exceptionHandled)
        {
            return pendingResult;
        }

        return pendingResult.UpdateEmpty(ExecutionResult.Success(RuntimeValue.Undefined));
    }

    /// <summary>
    /// Core implementation for handling catch blocks, shared between sync and async paths.
    /// </summary>
    private async ValueTask<(bool Handled, ExecutionResult Result)> HandleCatchBlockCore(
        IEvaluationContext ctx,
        Stmt.TryCatch tryCatch,
        RuntimeValue errorValue,
        bool fromHostException)
    {
        if (tryCatch.CatchBlock != null)
        {
            if (DebugController != null)
                NotifyDebuggerCaughtException(errorValue.ToObject());
            RuntimeEnvironment catchEnv = CreateCatchEnvironment(
                tryCatch, errorValue, fromHostException);

            if (tryCatch.CatchBlock.Any(statement => statement is Stmt.Using))
                return (true, await ExecuteUsingHandlerBlockCore(ctx, tryCatch.CatchBlock, catchEnv));

            using (PushScope(catchEnv))
            {
                ReserveLexicalDeclarations(tryCatch.CatchBlock);
                try
                {
                    var completion = ExecutionResult.Success();
                    foreach (var catchStmt in tryCatch.CatchBlock)
                    {
                        var catchResult = (await ctx.ExecuteStmtAsync(catchStmt)).UpdateEmpty(completion);
                        if (catchResult.IsAbrupt)
                        {
                            return (true, catchResult);
                        }
                        completion = catchResult;
                    }
                    return (true, completion);
                }
                catch (GeneratorReturnException grex)
                {
                    // A return injected at a yield in catch must also run finally.
                    return (true, ExecutionResult.Return(RuntimeValue.FromBoxed(grex.Value)));
                }
                catch (Runtime.Exceptions.WorkerTerminatedException)
                {
                    // worker.terminate() abort raised while running a guest catch block —
                    // re-throw so it unwinds the worker thread instead of being re-caught.
                    throw;
                }
                catch (Exception ex)
                {
                    object? catchError = ex is StructuredClone.DataCloneError
                        ? TranslateException(ex)
                        : ex is ThrowException tex ? tex.Value : ex.Message;
                    return (true, ExecutionResult.Throw(catchError, fromGuestThrow: ex is ThrowException));
                }
            }
        }
        return (false, ExecutionResult.Throw(errorValue, fromGuestThrow: !fromHostException));
    }

    /// <summary>
    /// Executes one handler list and restores its outer scope before catch dispatch.
    /// </summary>
    private async ValueTask<ExecutionResult> ExecuteHandlerBlockCore(IEvaluationContext ctx, List<Stmt> statements)
    {
        if (statements.Any(statement => statement is Stmt.Using))
            return await ExecuteUsingHandlerBlockCore(ctx, statements, CreateHandlerEnvironment());

        using var scope = PushScope(CreateHandlerEnvironment());
        ReserveLexicalDeclarations(statements);
        var completion = ExecutionResult.Success();
        foreach (var stmt in statements)
        {
            var result = (await ctx.ExecuteStmtAsync(stmt)).UpdateEmpty(completion);
            if (result.IsAbrupt) return result;
            completion = result;
        }
        return completion;
    }

    /// <summary>
    /// Executes a try/catch/finally statement with proper exception handling.
    /// Pure sync implementation that avoids async overhead.
    /// </summary>
    /// <param name="tryCatch">The try/catch statement AST node.</param>
    /// <remarks>
    /// Handles <see cref="ThrowException"/> from user throw statements. Ensures finally block
    /// executes for all exit paths including return, break, and continue. The catch parameter
    /// is bound in a new scope.
    /// </remarks>
    /// <seealso href="https://developer.mozilla.org/en-US/docs/Web/JavaScript/Reference/Statements/try...catch">MDN try...catch</seealso>
    private ExecutionResult ExecuteTryCatch(Stmt.TryCatch tryCatch)
    {
        ExecutionResult pendingResult = ExecutionResult.Success();
        bool exceptionHandled = false;

        try
        {
            pendingResult = ExecuteHandlerBlock(tryCatch.TryBlock);
            if (pendingResult.Type == ExecutionResult.ResultType.Throw)
            {
                (exceptionHandled, pendingResult) = HandleCatchBlock(
                    tryCatch, pendingResult.Value, fromHostException: !pendingResult.FromGuestThrow);
            }
        }
        catch (GeneratorReturnException grex)
        {
            // A generator.return(v) abrupt completion injected at a yield point inside this
            // try. A return is not catchable, so bypass the catch clause and record a Return;
            // the finally block below still runs (ECMA-262 §27.5.3.4).
            pendingResult = ExecutionResult.Return(RuntimeValue.FromBoxed(grex.Value));
        }
        catch (Runtime.Exceptions.WorkerTerminatedException)
        {
            // worker.terminate() abort — a worker cannot catch its own termination; re-throw
            // ahead of the guest catch so it unwinds the worker thread (skips this catch/finally).
            throw;
        }
        catch (Exception ex)
        {
            // A re-caught ThrowException is a genuine guest throw crossing back through a host
            // frame (callback / interop / Promise executor) — bind it verbatim and keep its guest
            // origin. Only a true host C# exception is host-translated and re-typed at the catch
            // binding (#694), so derive fromHostException from the exception kind.
            bool isGuestThrow = ex is ThrowException;
            RuntimeValue errorValue = RuntimeValue.FromBoxed(TranslateException(ex));
            pendingResult = ExecutionResult.Throw(errorValue, fromGuestThrow: isGuestThrow);
            (exceptionHandled, pendingResult) = HandleCatchBlock(
                tryCatch, errorValue, fromHostException: !isGuestThrow);
        }

        // Always execute finally
        if (tryCatch.FinallyBlock != null)
        {
            var finallyResult = ExecuteHandlerBlock(tryCatch.FinallyBlock);
            if (finallyResult.IsAbrupt)
            {
                // Finally block overrides previous jump/throw
                return finallyResult.UpdateEmpty(ExecutionResult.Success(RuntimeValue.Undefined));
            }
        }

        if (pendingResult.Type == ExecutionResult.ResultType.Throw && !exceptionHandled)
        {
            return pendingResult;
        }

        return pendingResult.UpdateEmpty(ExecutionResult.Success(RuntimeValue.Undefined));
    }

    /// <summary>
    /// Pure sync implementation for handling catch blocks.
    /// </summary>
    private (bool Handled, ExecutionResult Result) HandleCatchBlock(
        Stmt.TryCatch tryCatch,
        RuntimeValue errorValue,
        bool fromHostException)
    {
        if (tryCatch.CatchBlock != null)
        {
            if (DebugController != null)
                NotifyDebuggerCaughtException(errorValue.ToObject());
            RuntimeEnvironment catchEnv = CreateCatchEnvironment(
                tryCatch, errorValue, fromHostException);

            if (tryCatch.CatchBlock.Any(statement => statement is Stmt.Using))
                return (true, ExecuteBlock(tryCatch.CatchBlock, catchEnv));

            using (PushScope(catchEnv))
            {
                ReserveLexicalDeclarations(tryCatch.CatchBlock);
                try
                {
                    var completion = ExecutionResult.Success();
                    foreach (var catchStmt in tryCatch.CatchBlock)
                    {
                        var catchResult = Execute(catchStmt).UpdateEmpty(completion);
                        if (catchResult.IsAbrupt)
                        {
                            return (true, catchResult);
                        }
                        completion = catchResult;
                    }
                    return (true, completion);
                }
                catch (GeneratorReturnException grex)
                {
                    // generator.return(v) injected at a yield inside this catch block:
                    // propagate as a Return (which runs the enclosing finally) rather than
                    // re-throwing it as a guest error (ECMA-262 §27.5.3.4).
                    return (true, ExecutionResult.Return(RuntimeValue.FromBoxed(grex.Value)));
                }
                catch (Runtime.Exceptions.WorkerTerminatedException)
                {
                    // worker.terminate() abort raised while running a guest catch block —
                    // re-throw so it unwinds the worker thread instead of being re-caught.
                    throw;
                }
                catch (Exception ex)
                {
                    object? catchError = ex is StructuredClone.DataCloneError
                        ? TranslateException(ex)
                        : ex is ThrowException tex ? tex.Value : ex.Message;
                    return (true, ExecutionResult.Throw(catchError, fromGuestThrow: ex is ThrowException));
                }
            }
        }
        return (false, ExecutionResult.Throw(errorValue, fromGuestThrow: !fromHostException));
    }

    private RuntimeEnvironment CreateCatchEnvironment(
        Stmt.TryCatch tryCatch,
        RuntimeValue errorValue,
        bool fromHostException)
    {
        if (tryCatch.CatchParam == null)
            return new RuntimeEnvironment(_environment);

        // Only host-exception messages carry a stringified JS error type to recover
        // (#694). A genuine guest throw is already represented as an unboxed
        // RuntimeValue and can be installed directly in the catch scope.
        RuntimeValue caughtValue = fromHostException
            ? RuntimeValue.FromBoxed(CoerceCaughtValueForBinding(errorValue.ToObject()))
            : errorValue;
        return new RuntimeEnvironment(
            _environment, tryCatch.CatchParam.Lexeme, caughtValue);
    }

    /// <summary>
    /// Creates a lexical handler scope without changing existing var placement.
    /// </summary>
    private RuntimeEnvironment CreateHandlerEnvironment()
    {
        var previous = _environment;
        return new RuntimeEnvironment(previous)
        {
            VarDeclarationTarget = previous.VarDeclarationTarget ?? previous
        };
    }

    private ExecutionResult ExecuteHandlerBlock(List<Stmt> statements)
    {
        if (statements.Any(statement => statement is Stmt.Using))
            return ExecuteBlock(statements, CreateHandlerEnvironment());

        using var scope = PushScope(CreateHandlerEnvironment());
        ReserveLexicalDeclarations(statements);
        var completion = ExecutionResult.Success();
        foreach (var stmt in statements)
        {
            var result = Execute(stmt).UpdateEmpty(completion);
            if (result.IsAbrupt) return result;
            completion = result;
        }
        return completion;
    }

    /// <summary>
    /// Executes a for...of loop, iterating over array elements.
    /// </summary>
    /// <param name="forOf">The for...of statement AST node.</param>
    /// <remarks>
    /// Creates a new scope for each iteration with the loop variable bound to the current element.
    /// Supports break and continue via <see cref="ExecutionResult"/> signals.
    /// </remarks>
    /// <seealso href="https://www.typescriptlang.org/docs/handbook/iterators-and-generators.html#forof-statements">TypeScript for...of</seealso>
    private ExecutionResult ExecuteForOf(Stmt.ForOf forOf)
    {
        // Drain before evaluating the iterable so a labeled loop produced by the iterable
        // expression (e.g. an IIFE) can't steal this loop's label.
        var labels = TakePendingLoopLabels();
        object? iterable = Evaluate(forOf.Iterable);

        // Preserve range numbers through the loop binding. The factory and
        // captured next can both be overridden, even on a native generator.
        if (iterable is SharpTSGenerator && TryGetCustomIteratorProtocol(iterable) is { } record)
        {
            var intrinsic = ReferenceEquals(record.Next, _intrinsicGeneratorNext)
                ? record.Iterator as SharpTSGenerator : null;
            return IterateWithBreakContinue(EnumerateIteratorRecord(record), static step => step.ToRuntimeValue(),
                forOf.Variable, forOf.IsDeclaration && !forOf.IsVar, forOf.Body, labels, intrinsic);
        }

        // First, check for Symbol.iterator protocol on objects/instances
        IEnumerable<object?>? customIterator = TryGetSymbolIterator(iterable);
        if (customIterator != null)
        {
            return IterateWithBreakContinue(customIterator, forOf.Variable, forOf.IsDeclaration && !forOf.IsVar, forOf.Body, labels);
        }

        // Get elements based on iterable type.
        // NOTE: three near-copies of this switch exist — here, GetIterableElements (spread /
        // yield*), and the for-await-of one in Interpreter.Async.cs. They have drifted before:
        // typed arrays were iterable in only one of them, so `for (const b of u8)` threw while
        // `[...u8]` worked. Add new iterable kinds to all three. (#1282)
        IEnumerable<object?> elements = iterable switch
        {
            SharpTSArray array => array,
            SharpTSBuffer buffer => buffer.Data.Select(b => (object?)(double)b),  // yields byte values as numbers
            SharpTSTypedArray typed => typed.ToArray(),    // %TypedArray%.prototype[@@iterator]
            SharpTSMap map => map.Entries().Elements,      // yields [key, value] arrays
            SharpTSSet set => set.Values().Elements,       // yields values
            SharpTSIterator iter => iter.Elements,
            SharpTSGenerator => throw new ThrowException(new SharpTSTypeError("[Symbol.iterator] must be a function")),
            string s => StringBuiltIns.IterateCodePoints(s),
            List<object?> list => list,                    // plain List<object?>
            IEnumerable<object?> enumerable => enumerable, // IEnumerable<object?> (e.g., SharpTSIntlSegments)
            _ => throw new ThrowException(new SharpTSTypeError(
                "for...of requires an iterable (array, Map, Set, or iterator)."))
        };

        return IterateWithBreakContinue(elements, forOf.Variable, forOf.IsDeclaration && !forOf.IsVar, forOf.Body, labels);
    }

    /// <summary>
    /// Executes a for...in loop, iterating over object property names.
    /// </summary>
    /// <param name="forIn">The for...in statement AST node.</param>
    /// <remarks>
    /// Iterates over enumerable property names (keys) of objects, instances, or array indices.
    /// Creates a new scope for each iteration. Supports break and continue.
    /// </remarks>
    /// <seealso href="https://developer.mozilla.org/en-US/docs/Web/JavaScript/Reference/Statements/for...in">MDN for...in</seealso>
    private ExecutionResult ExecuteForIn(Stmt.ForIn forIn)
    {
        var labels = TakePendingLoopLabels();
        object? obj = Evaluate(forIn.Object);

        IEnumerable<string> keys = obj switch
        {
            SharpTSProxy proxy => proxy.TrapOwnEnumerableKeys(this),
            SharpTSClass klass => EnumeratePrototypeForInKeys(klass),
            ISharpTSCallable callable => EnumeratePrototypeForInKeys(callable),
            ISharpTSOwnPropertyObject ownPropertyObject => ownPropertyObject.OwnProperties.OwnEnumerableKeys(),
            // Own enumerable keys only, hiding boxed-primitive internal slots and
            // honoring enumerability — consistent with Object.keys (#475).
            // Snapshot candidates before the body; keep descriptor checks live.
            SharpTSObject o => o.OwnVisibleStringKeys().ToArray().Where(o.IsOwnEnumerableProperty),
            SharpTSInstance i => i.OwnEnumerableKeys(),
            // for...in skips holes per ECMA-262 (only own enumerable index properties
            // that actually exist — holes don't).
            SharpTSArray a => a.OwnEnumerableKeys(),
            SharpTSMath math => math.OwnEnumerableKeys(),
            SharpTSJSON json => json.OwnEnumerableKeys(),
            SharpTSDate date => date.OwnEnumerableKeys(),
            SharpTSRegExp regex => regex.OwnEnumerableKeys(),
            SharpTSGlobalThis globalThis => globalThis.OwnEnumerableKeys(),
            // Every built-in prototype singleton at once — Object/Array/String/Number/
            // Boolean/Function.prototype. Naming them individually is how Object.prototype
            // and Number.prototype came to be missing here ("for...in requires an object").
            ISharpTSMutableBuiltIn builtInPrototype => builtInPrototype.OwnEnumerableKeys(),
            // Plain Dictionary<string, object?> from runtime helpers (e.g.,
            // Web Streams iterator results) — see SharpTSReadableStream.MakeReadResult.
            IDictionary<string, object?> d => d.Keys,
            _ => throw new InterpreterException("for...in requires an object.")
        };

        return IterateWithBreakContinue(keys.Cast<object?>(), forIn.Variable, forIn.IsDeclaration && !forIn.IsVar, forIn.Body, labels);
    }

    private IEnumerable<string> EnumeratePrototypeForInKeys(object receiver)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        object? current = receiver;
        for (int depth = 0; depth < 64 && current is not (null or SharpTSUndefined); depth++)
        {
            var keys = (SharpTSArray)ObjectBuiltIns.GetOwnPropertyNames(this, [current])!;
            foreach (var key in keys.OfType<string>())
            {
                if (!visited.Add(key)) continue;
                if (ObjectBuiltIns.OwnPropertyDescriptorOf(this, current, key)?.Enumerable == true)
                    yield return key;
            }
            current = ObjectBuiltIns.PrototypeOf(this, current);
        }
    }

    internal readonly record struct SyncIteratorRecord(object Iterator, ISharpTSCallable Next);

    /// <summary>
    /// Acquires a custom synchronous iterator and captures its next method once.
    /// The record retains the actual returned object, including native generators.
    /// Callers supply Iterator as the receiver when invoking Next.
    /// </summary>
    /// <returns>
    /// Null for source kinds handled by the caller's enumerable adapter,
    /// without reading their factory. Once a custom factory lookup starts,
    /// acquisition either returns its record or throws; callers never reacquire it.
    /// </returns>
    internal SyncIteratorRecord? TryGetCustomIteratorProtocol(object? iterable)
    {
        if (iterable is not (SharpTSObject or SharpTSInstance or SharpTSGenerator or bool or double))
            return null;

        // Primitive operands inherit the factory from their intrinsic prototype;
        // accessors and the factory still receive the original primitive value.
        object? iteratorFn = iterable switch
        {
            bool => GetSymbolPropertyValue(GetBooleanPrototype(), SharpTSSymbol.Iterator, iterable),
            double => GetSymbolPropertyValue(GetNumberPrototype(), SharpTSSymbol.Iterator, iterable),
            _ => GetSymbolPropertyValue(iterable, SharpTSSymbol.Iterator)
        };
        if (iteratorFn is not ISharpTSCallable factory)
            throw new ThrowException(new SharpTSTypeError("[Symbol.iterator] must be a function"));

        object? iterator = FunctionBuiltIns.CallWithThis(this, factory, iterable, []);
        if (!RuntimeValue.FromBoxed(iterator).IsObject)
            throw new ThrowException(new SharpTSTypeError("[Symbol.iterator]() must return an object"));

        object? next = GetPropertyValue(iterator, "next");
        if (next is not ISharpTSCallable callable)
            throw new ThrowException(new SharpTSTypeError("Iterator next property must be callable"));
        return new SyncIteratorRecord(iterator!, callable);
    }

    /// <summary>
    /// Attempts to get an iterator from an object using the Symbol.iterator protocol.
    /// </summary>
    /// <returns>An enumerable of values if the object has a Symbol.iterator, null otherwise.</returns>
    private IEnumerable<object?>? TryGetSymbolIterator(object? iterable)
    {
        if (iterable is bool or double)
        {
            object prototype = iterable is bool ? GetBooleanPrototype() : GetNumberPrototype();
            var iteratorFn = GetSymbolPropertyValue(prototype, SharpTSSymbol.Iterator, iterable);
            if (iteratorFn is null or SharpTSUndefined)
                return null;
            if (iteratorFn is not ISharpTSCallable)
                throw new ThrowException(new SharpTSTypeError("[Symbol.iterator] must be a function"));
            return EnumerateWithIteratorProtocol(BindMemberCallReceiver(iteratorFn, iterable)!);
        }

        if (iterable is SharpTSProxy or (ISharpTSCallable and not SharpTSClass))
        {
            // Callables can also carry an iterator. Read it once so getters
            // and proxy traps run only once, including for Array.from fallback.
            var iteratorFn = GetSymbolPropertyValue(iterable, SharpTSSymbol.Iterator);
            if (iteratorFn is null or SharpTSUndefined)
                return null;
            if (iteratorFn is not ISharpTSCallable)
                throw new ThrowException(new SharpTSTypeError("[Symbol.iterator] must be a function"));
            return EnumerateWithIteratorProtocol(BindMemberCallReceiver(iteratorFn, iterable)!);
        }

        if (iterable is SharpTSMap or SharpTSSet)
        {
            var iteratorFn = GetSymbolPropertyValue(iterable, SharpTSSymbol.Iterator);
            if (iteratorFn is not ISharpTSCallable)
                throw new ThrowException(new SharpTSTypeError("[Symbol.iterator] must be a function"));
            return EnumerateWithIteratorProtocol(BindMemberCallReceiver(iteratorFn, iterable)!);
        }

        if (iterable is SharpTSGenerator generator)
        {
            var iteratorFn = GetSymbolPropertyValue(generator, SharpTSSymbol.Iterator);
            if (iteratorFn is null or SharpTSUndefined) return null;
            if (iteratorFn is not ISharpTSCallable)
                throw new ThrowException(new SharpTSTypeError("[Symbol.iterator] must be a function"));
            return EnumerateWithIteratorProtocol(BindMemberCallReceiver(iteratorFn, generator)!);
        }

        // Class constructors can implement the protocol through static methods or getters.
        // Property reads preserve the canonical function; acquisition supplies the receiver.
        if (iterable is SharpTSClass klass)
        {
            var iteratorFn = GetClassSymbolValue(klass, SharpTSSymbol.Iterator);
            if (iteratorFn is null or SharpTSUndefined)
                return null;
            if (iteratorFn is not ISharpTSCallable)
                throw new ThrowException(new SharpTSTypeError(
                    "[Symbol.iterator] must be a function"));
            iteratorFn = BindMemberCallReceiver(iteratorFn, klass)!;
            return EnumerateWithIteratorProtocol(iteratorFn);
        }

        // A for-of loop requires an iterator even if the prototype hides it.
        if (iterable is SharpTSArray array && RequiresArrayIteratorProtocol(array))
            return GetArrayIteratorElements(array) ??
                throw new ThrowException(new SharpTSTypeError("[Symbol.iterator] must be a function"));

        // Check for Symbol.iterator on SharpTSObject
        if (iterable is SharpTSObject obj)
        {
            object? iteratorFn;
            if (obj.TryGetSymbolAccessor(SharpTSSymbol.Iterator, out var iteratorGetter, out _))
            {
                iteratorFn = iteratorGetter is null
                    ? SharpTSUndefined.Instance
                    : FunctionBuiltIns.CallWithThis(this, iteratorGetter, obj, []);
            }
            else
            {
                iteratorFn = obj.GetBySymbol(SharpTSSymbol.Iterator);
            }
            // GetMethod treats both null and undefined as an absent method.
            // Array.from may then use indexed reads; required consumers reject absence.
            if (iteratorFn is not null and not SharpTSUndefined)
            {
                if (iteratorFn is not ISharpTSCallable)
                    throw new ThrowException(new SharpTSTypeError(
                        "[Symbol.iterator] must be a function"));
                // Bind 'this' to the object for a function expression / object method shorthand,
                // including generator forms (`[Symbol.iterator]: function*(){ this... }`, #775).
                iteratorFn = BindMemberCallReceiver(iteratorFn, obj)!;
                return EnumerateWithIteratorProtocol(iteratorFn);
            }
        }

        // Check for Symbol.iterator on SharpTSInstance
        if (iterable is SharpTSInstance inst)
        {
            var iteratorFn = inst.GetBySymbol(SharpTSSymbol.Iterator);
            // Fall back to a declared symbol-keyed method on the class chain
            // (`class C { [Symbol.iterator]() {...} }`, including generator forms).
            if (iteratorFn == null && inst.GetClass().FindSymbolMethod(SharpTSSymbol.Iterator) is { } symMethod)
            {
                iteratorFn = SharpTSClass.BindMethod(symMethod, inst);
            }
            if (iteratorFn != null)
            {
                if (iteratorFn is not ISharpTSCallable)
                    throw new ThrowException(new SharpTSTypeError(
                        "[Symbol.iterator] must be a function"));
                // Bind 'this' to the instance for a function expression / object method shorthand,
                // including generator forms (#775).
                iteratorFn = BindMemberCallReceiver(iteratorFn, inst)!;
                return EnumerateWithIteratorProtocol(iteratorFn);
            }
        }

        return null;
    }

    private IEnumerable<object?>? GetArrayIteratorElements(SharpTSArray array)
    {
        var iteratorFn = GetSymbolPropertyValue(array, SharpTSSymbol.Iterator);
        if (iteratorFn is null or SharpTSUndefined)
            return null;
        if (iteratorFn is not ISharpTSCallable)
            throw new ThrowException(new SharpTSTypeError("[Symbol.iterator] must be a function"));
        return EnumerateWithIteratorProtocol(BindMemberCallReceiver(iteratorFn, array)!);
    }

    private bool RequiresArrayIteratorProtocol(SharpTSArray array)
        => array.HasSymbolProperty(SharpTSSymbol.Iterator)
            || array.HasExplicitPrototype
            || array is SharpTSArraySubclassInstance
            || (array.IntrinsicPrototype ?? _arrayPrototype) is { HasIntrinsicIterator: false };

    /// <summary>
    /// Iterates using the JavaScript iterator protocol: calls next() until done is true.
    /// </summary>
    private IEnumerable<object?> EnumerateWithIteratorProtocol(object iteratorFn)
    {
        // Call the iterator function to get the iterator object
        object? iterator;
        if (iteratorFn is ISharpTSCallable callable)
        {
            iterator = callable.Call(this, []);
        }
        else if (iteratorFn is SharpTSFunction fn)
        {
            iterator = fn.Call(this, []);
        }
        else
        {
            throw new ThrowException(new SharpTSTypeError(
                "[Symbol.iterator] must be a function"));
        }

        // An iterator can itself be a function object. Use ordinary property
        // lookup to capture next once and look up return only on close.
        if (iterator is SharpTSIteratorObject or SharpTSGenerator or ISharpTSCallable)
        {
            if (GetPropertyValue(iterator, "next") is not ISharpTSCallable next)
                throw new ThrowException(new SharpTSTypeError("Iterator.next must be a function."));
            foreach (var step in EnumerateIteratorRecord(new(iterator, next)))
                yield return step.BoxedValue;
            yield break;
        }

        if (iterator is SharpTSIterator nativeIterator)
        {
            bool nativeDone = true;
            try
            {
                while (true)
                {
                    nativeDone = true;
                    ThrowIfExecutionCancelled();
                    var next = nativeIterator.Next();
                    if (next.Done)
                        yield break;
                    nativeDone = false;
                    yield return next.Value;
                }
            }
            finally
            {
                if (!nativeDone)
                    nativeIterator.Return(SharpTSUndefined.Instance);
            }
        }

        if (iterator is IEnumerable<object?> directEnumerable and not SharpTSObject and not SharpTSInstance)
        {
            foreach (var item in directEnumerable)
                yield return item;
            yield break;
        }

        if (iterator is not (SharpTSObject or SharpTSInstance))
            throw new ThrowException(new SharpTSTypeError(
                "[Symbol.iterator]() must return an object"));

        // Iterate using the iterator protocol. The surrounding try/finally
        // implements ECMA-262 7.4.6 IteratorClose: when iteration is abandoned
        // before the iterator reports done — a for-of break/throw, or a spread/
        // Array.from element callback throwing (the C# enumerator is disposed on
        // any early foreach/.ToList() exit) — invoke the iterator's return() so
        // it can clean up. `iteratorDone` suppresses the close on normal
        // exhaustion (a completed iterator must not be re-closed). yield is
        // legal here because the try has only a finally, no catch.
        // Capture Get(iterator, "next") before entering the close region.
        // Getter results still need the iterator receiver; lexical arrows do not.
        object? nextMethod = iterator is SharpTSObject nextObject
            ? EvaluateGetOnRecord(nextObject, "next")
            : EvaluateGetOnInstanceRV((SharpTSInstance)iterator,
                new Token(TokenType.IDENTIFIER, "next", null, 0)).ToObject();
        nextMethod = BindMemberCallReceiver(nextMethod, iterator);

        // Only abandonment after a successful IteratorStepValue closes. A
        // failure in next/done/value itself marks the iterator completed.
        bool iteratorDone = true;
        try
        {
            while (true)
            {
                iteratorDone = true;
                // Honor the VM timeout token. A custom iterator whose next() never
                // reports done — or whose done/value getters loop — would otherwise
                // spin this thread forever, past the timeout. Under the Test262
                // harness the timed-out test's worker thread is a background thread
                // that keeps running after the runner returns Timeout, leaking a
                // CPU-pegged orphan thread for the rest of the process's life. The
                // accumulating orphans starve later tests and turn the interpreted
                // baseline non-deterministic under load. Checking here unwinds the
                // enumerator (it is consumed via .ToList()/foreach by spread,
                // Array.from, yield*, etc.) so the thread actually exits.
                ThrowIfExecutionCancelled();

                // Call next()
                object? result;
                if (nextMethod is ISharpTSCallable nextCallable)
                {
                    result = nextCallable.Call(this, []);
                }
                else if (nextMethod is SharpTSFunction nextFn)
                {
                    result = nextFn.Call(this, []);
                }
                else
                {
                    throw new ThrowException(new SharpTSTypeError("Iterator.next must be a function."));
                }

                if (result is null or SharpTSUndefined or double or string or bool or SharpTSBigInt or SharpTSSymbol)
                    throw new ThrowException(new SharpTSTypeError("Iterator.next must return an object."));

                // Get done and value from result
                bool done = false;
                object? value = null;

                if (result is SharpTSObject resultObj)
                {
                    // ECMA-262 7.4.5 IteratorComplete / 7.4.4 IteratorValue read
                    // `done` then `value` via Get(), which invokes accessor getters
                    // and walks the prototype chain. `resultObj.GetProperty` reads
                    // only own data fields, so a result with a `get done()`/
                    // `get value()` accessor (e.g. Test262's poisoned-iterator
                    // tests: `Object.defineProperty(r, 'value', { get() { throw } })`)
                    // never fired the getter — `done` stayed undefined/falsy and the
                    // loop spun forever instead of surfacing the throw. Read `value`
                    // only when not done, matching IteratorStep (don't invoke the
                    // value getter once the iterator has completed).
                    done = IsTruthy(EvaluateGetOnRecord(resultObj, "done"));
                    value = done ? null : EvaluateGetOnRecord(resultObj, "value");
                }
                else if (result is SharpTSInstance resultInst)
                {
                    var doneTok = new Token(TokenType.IDENTIFIER, "done", null, 0);
                    var valueTok = new Token(TokenType.IDENTIFIER, "value", null, 0);
                    done = EvaluateGetOnInstanceRV(resultInst, doneTok).IsTruthy();
                    value = done ? null : EvaluateGetOnInstanceRV(resultInst, valueTok).ToObject();
                }
                else if (result is SharpTSProxy resultProxy)
                {
                    done = IsTruthy(resultProxy.TrapGet("done", this));
                    value = done ? null : resultProxy.TrapGet("value", this);
                }

                if (done)
                {
                    iteratorDone = true;
                    yield break;
                }

                iteratorDone = false;
                yield return value;
            }
        }
        finally
        {
            // IteratorClose: only when the consumer abandoned us early (see above).
            if (!iteratorDone)
                TryCallIteratorReturn(iterator);
        }
    }

    // Only the captured intrinsic on an actual generator can skip creating the
    // public result. IteratorClose reads return at the point of abandonment,
    // even if the body installed it (#4084).
    private IEnumerable<SharpTSGenerator.Step> EnumerateIteratorRecord(SyncIteratorRecord record)
    {
        var intrinsic = ReferenceEquals(record.Next, _intrinsicGeneratorNext)
            ? record.Iterator as SharpTSGenerator : null;
        bool done = true;
        try
        {
            while (true)
            {
                done = true;
                ThrowIfExecutionCancelled();
                SharpTSGenerator.Step step;
                if (intrinsic is not null)
                {
                    step = intrinsic.NextIterationStep();
                    if (step.Done) yield break;
                }
                else
                {
                    var result = FunctionBuiltIns.CallWithThis(this, record.Next, record.Iterator, []);
                    if (!RuntimeValue.FromBoxed(result).IsObject)
                        throw new ThrowException(new SharpTSTypeError("Iterator.next must return an object."));
                    if (IsTruthy(GetPropertyValue(result, "done"))) yield break;
                    step = new SharpTSGenerator.Step(GetPropertyValue(result, "value"), Done: false);
                }
                done = false;
                yield return step;
            }
        }
        finally
        {
            if (!done) TryCallIteratorReturn(record.Iterator);
        }
    }

    /// <summary>
    /// ECMA-262 7.4.6 IteratorClose: invoke an iterator's <c>return()</c> method
    /// when iteration is abandoned before the iterator reports done (a for-of
    /// break/throw, or a spread / <c>Array.from(items, mapFn)</c> element callback
    /// throwing). The consumer preserves an existing throw completion while
    /// disposing its enumerator. Other completions propagate close failures.
    /// </summary>
    private void TryCallIteratorReturn(object? iterator)
    {
        object? returnMethod = GetPropertyValue(iterator, "return");
        if (returnMethod is null or SharpTSUndefined) return;
        if (returnMethod is not ISharpTSCallable callable)
            throw new ThrowException(new SharpTSTypeError("Iterator.return must be a function."));

        object? result = FunctionBuiltIns.CallWithThis(this, callable, iterator, []);
        if (!RuntimeValue.FromBoxed(result).IsObject)
            throw new ThrowException(new SharpTSTypeError("Iterator.return must return an object."));
    }

    /// <summary>
    /// Runs IteratorClose for a raw iterator record owned by a spec-level
    /// built-in algorithm (not by the C# enumerable adapter).
    /// </summary>
    internal void CloseIterator(object? iterator, bool preserveThrow = false)
    {
        try { TryCallIteratorReturn(iterator); }
        catch (Exception error) when (preserveThrow &&
            error is not (OperationCanceledException or WorkerTerminatedException or ThreadInterruptedException))
        {
            // Guest cleanup failures cannot replace an existing throw. Host
            // cancellation still aborts without being converted into guest work.
        }
    }

    // Constructors that consume an iterator must observe the live array
    // iterator (including a replaced next), even for a plain packed array.
    internal SharpTSArray CopyIterableToArray(object? value)
    {
        var elements = value is SharpTSArray array
            ? GetArrayIteratorElements(array) ?? throw new ThrowException(
                new SharpTSTypeError("[Symbol.iterator] must be a function"))
            : GetIterableElements(value);
        return new SharpTSArray(elements) { IntrinsicPrototype = GetArrayPrototype() };
    }

    /// <summary>
    /// Gets iterable elements from any iterable value, including custom iterables with Symbol.iterator.
    /// This method is used by spread operators and yield* to uniformly handle all iterable types.
    /// </summary>
    /// <param name="value">The value to iterate.</param>
    /// <returns>An enumerable of the value's elements.</returns>
    /// <exception cref="Exception">Thrown if the value is not iterable.</exception>
    internal IEnumerable<object?> GetIterableElements(object? value)
    {
        if (TryGetIterableElements(value, out var elements))
            return elements;

        throw new ThrowException(new SharpTSTypeError(value == null
            ? "Cannot spread null or undefined."
            : $"Value of type '{value.GetType().Name}' is not iterable. Expected an array, string, Map, Set, generator, or object with [Symbol.iterator]."));
    }

    /// <summary>
    /// Acquires iterable elements once, retaining any selected Symbol.iterator method.
    /// Returns false for noniterable sources so Array.from can use its array-like fallback.
    /// </summary>
    internal bool TryGetIterableElements(object? value, [NotNullWhen(true)] out IEnumerable<object?>? elements)
    {
        // Array.from reads indices if GetMethod returns undefined. A spread
        // must reject the same source. Do not fall back to native enumeration.
        if (value is SharpTSArray array)
        {
            elements = RequiresArrayIteratorProtocol(array) ? GetArrayIteratorElements(array) : array;
            return elements != null;
        }

        // Prefer the guest protocol before falling back to known native carriers.
        elements = TryGetSymbolIterator(value);
        if (elements != null)
            return true;

        // The ordinary GetMethod above is authoritative for generators, even
        // though their host carrier also implements IEnumerable.
        if (value is SharpTSGenerator) return false;

        // Fall back to known iterable types
        elements = value switch
        {
            SharpTSMap map => map.Entries().Elements,      // yields [key, value] arrays
            SharpTSSet set => set.Values().Elements,       // yields values
            SharpTSIterator iter => iter.Elements,
            // Typed arrays and Buffers are iterable in JS (%TypedArray%.prototype[@@iterator]),
            // and the compiled path expands them, but they carry no Symbol.iterator in this
            // runtime so TryGetSymbolIterator above misses them. Read their elements directly
            // instead of throwing "not iterable". (#1282)
            SharpTSTypedArray typed => typed.ToArray(),
            SharpTSBuffer buf => buf.Data.Select(b => (object?)(double)b),
            string s => StringBuiltIns.IterateCodePoints(s),
            List<object?> list => list,                    // plain List<object?>
            IEnumerable<object?> enumerable => enumerable, // IEnumerable<object?> (e.g., SharpTSIntlSegments)
            _ => null
        };
        return elements != null;
    }

    /// <summary>
    /// ECMA-262 array-like read (Array.from on a non-iterable): ToLength(Get(src,"length")),
    /// then Get(src, 0..len-1). Missing indices yield undefined — so Array.from({length:3})
    /// produces [undefined, undefined, undefined].
    /// </summary>
    internal List<object?> ReadArrayLikeElements(object? value)
    {
        long len = ArrayBuiltIns.ToLength(GetPropertyValue(value, "length"), this);
        var result = new List<object?>(len > int.MaxValue ? int.MaxValue : (int)len);
        for (long i = 0; i < len; i++)
            result.Add(GetPropertyValue(value, i.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        return result;
    }

    /// <summary>
    /// Captures an array-like's length now, then reads each element when the
    /// consumer advances so a mapper can change an unvisited property.
    /// </summary>
    internal IEnumerable<object?> EnumerateArrayLikeElements(object? value)
    {
        long length = ArrayBuiltIns.ToLength(GetPropertyValue(value, "length"), this);
        return Enumerate();

        IEnumerable<object?> Enumerate()
        {
            for (long index = 0; index < length; index++)
                yield return GetPropertyValue(value,
                    index.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    /// <summary>
    /// Normalizes an array binding-pattern source through the iterator protocol (#685). Array
    /// destructuring (<c>const [a, b] = src</c>) desugars to positional index access, which is only
    /// correct for index-addressable sources. Plain arrays pass through unchanged (fast path). Typed
    /// arrays and buffers are index-addressable but NOT iterable via <see cref="GetIterableElements"/>,
    /// so they are materialized element-by-element into a fresh <see cref="SharpTSArray"/>; any other
    /// source — including <b>strings</b> — is materialized via <see cref="GetIterableElements"/> (the
    /// same routine spread uses) so the index access reads the iterated elements. Strings (#753) and
    /// typed arrays/buffers (#781) are intentionally materialized (not on the fast path) so a rest
    /// element binds a fresh <c>Array</c> rather than the trailing substring / typed-array slice
    /// (<c>const [a, ...rest] = "hi"</c> → <c>rest = ["i"]</c>; <c>const [a, ...rest] = u8</c> →
    /// <c>rest</c> is a real Array), matching ECMA-262; non-rest element values are identical either
    /// way. A genuinely non-iterable source throws "is not iterable", matching JS; the type checker
    /// already rejects those statically except behind <c>any</c>.
    /// </summary>
    internal object? NormalizeArrayDestructureSource(object? value)
    {
        switch (value)
        {
            case SharpTSArray array when !RequiresArrayIteratorProtocol(array):
                return value;
            // Typed arrays / buffers expose index access but no [Symbol.iterator] in this runtime, so
            // GetIterableElements would throw; read their elements directly into a fresh Array (#781).
            case SharpTSTypedArray typed:
                return typed.ToArray();
            case SharpTSBuffer buffer:
                return new SharpTSArray(buffer.Data.Select(b => (object?)(double)b).ToList());
        }

        return new SharpTSArray(GetIterableElements(value).ToList());
    }

    /// <summary>
    /// Keeps the iteration scope aligned with the resolver while assignment
    /// heads update their existing binding instead of declaring a new one.
    /// </summary>
    private RuntimeEnvironment CreateIterationEnvironment(Token variable, bool isDeclaration, object? value)
        => CreateIterationEnvironment(variable, isDeclaration, RuntimeValue.FromBoxed(value));

    private RuntimeEnvironment CreateIterationEnvironment(Token variable, bool isDeclaration, RuntimeValue value)
    {
        if (isDeclaration)
            return new RuntimeEnvironment(_environment, variable.Lexeme, value,
                isCatchParameter: false);
        RuntimeEnvironment loopEnv = new(_environment);
        AssignVariableValue(variable, value);
        return loopEnv;
    }

    // Only a single local arithmetic update can omit the iteration scope.
    // Check both sides of the assignment against their resolved lexical depths.
    private (Token Target, TokenType Operation)? GetNumericIterationUpdate(Token variable, Stmt body)
    {
        if (body is Stmt.Block { Statements: [var only] }) body = only;
        if (body is not Stmt.Expression { HasEmptyCompletion: false, Expr: Expr.Assign
            {
                IsVarRedeclaration: false, IsLexicalInitialization: false,
                Value: Expr.Binary { Left: Expr.Variable left, Right: Expr.Variable right } binary
            } assignment }
            || binary.Operator.Type is not (TokenType.PLUS or TokenType.MINUS or TokenType.STAR or TokenType.SLASH or TokenType.PERCENT)
            || variable.IsGeneratedTemporary || assignment.Name.IsGeneratedTemporary
            || left.Name.IsGeneratedTemporary || right.Name.IsGeneratedTemporary
            || assignment.Name.Lexeme != left.Name.Lexeme || variable.Lexeme != right.Name.Lexeme
            || _typeMap?.IsConstBinding(assignment.Name) == true
            || !_locals.TryGetValue(assignment, out int targetDepth) || targetDepth != 1
            || !_locals.TryGetValue(left, out int leftDepth) || leftDepth != 1
            || !_locals.TryGetValue(right, out int rightDepth) || rightDepth != 0)
            return null;
        return (assignment.Name, binary.Operator.Type);
    }

    // next() can mutate the accumulator or change the type of either operand.
    // Recheck each step before skipping the observable scope.
    private bool TryApplyNumericIterationUpdate(Token target, TokenType op, double right,
        SharpTSGenerator? intrinsic, out RuntimeValue value)
    {
        value = default;
        if (!CanOmitSynchronousScope) return false;
        var scope = _environment;
        string name = target.Lexeme;
        if (scope.VmLexicalBindings is not null || scope.HasObjectBinding(name)
            || scope.IsUninitializedLocally(name) || scope.GetAt(0, name) is not { IsNumber: true } left)
            return false;
        // A private numeric range has no observable steps between yields.
        // Commit before resuming the enumerator, including on a switch to the
        // worker path. Other iterators commit after every individual step.
        double result = left.AsNumber();
        do
        {
            result = op == TokenType.PLUS ? result + right : EvaluateArithmetic(op, result, right);
        } while (intrinsic is not null && intrinsic.TryAdvanceNumericRange(this, out right));
        value = RuntimeValue.FromNumber(result);
        scope.AssignAt(0, target, value);
        return true;
    }

    /// <summary>
    /// Iterates over elements with proper break/continue handling.
    /// </summary>
    private ExecutionResult IterateWithBreakContinue(IEnumerable<object?> elements, Token variable, bool isDeclaration, Stmt body, IReadOnlyList<string>? labels = null)
        => IterateWithBreakContinue(elements, RuntimeValue.FromBoxed, variable, isDeclaration, body, labels);

    private ExecutionResult IterateWithBreakContinue<T>(IEnumerable<T> elements, Func<T, RuntimeValue> readValue,
        Token variable, bool isDeclaration, Stmt body, IReadOnlyList<string>? labels,
        SharpTSGenerator? intrinsic = null)
    {
        var completion = ExecutionResult.Success(RuntimeValue.Undefined);
        var update = isDeclaration ? GetNumericIterationUpdate(variable, body) : null;
        var iterator = elements.GetEnumerator();
        bool preserveThrow = false;
        try
        {
            while (iterator.MoveNext())
            {
                ThrowIfExecutionCancelled();
                var current = readValue(iterator.Current);
                if (update is { } operation && current.IsNumber
                    && TryApplyNumericIterationUpdate(operation.Target, operation.Operation, current.AsNumber(),
                        intrinsic, out var value))
                {
                    completion = ExecutionResult.Success(value);
                    continue;
                }
                var loopEnv = CreateIterationEnvironment(variable, isDeclaration, current);

                using (PushScope(loopEnv))
                {
                    var result = UpdateLoopCompletion(ref completion, Execute(body));
                    preserveThrow = result.Type == ExecutionResult.ResultType.Throw;
                    var (shouldBreak, shouldContinue, abruptResult) = HandleLoopResult(result, labels);
                    if (shouldBreak) return completion;
                    if (shouldContinue) continue;
                    if (abruptResult.HasValue) return abruptResult.Value;

                    // Process any pending timer callbacks
                    ProcessPendingCallbacks(processMicrotasks: false);
                }
            }
            return completion;
        }
        catch
        {
            preserveThrow = true;
            throw;
        }
        finally
        {
            try { iterator.Dispose(); }
            catch when (preserveThrow)
            {
                // IteratorClose preserves an existing throw completion, including
                // guest throws represented by ExecutionResult rather than exceptions.
            }
        }
    }

    /// <summary>
    /// While loop for evaluators whose condition or body may suspend.
    /// Uses HandleLoopResult for consistent break/continue handling.
    /// </summary>
    private async ValueTask<ExecutionResult> ExecuteWhileCore(
        IEvaluationContext ctx,
        Stmt.While whileStmt,
        IReadOnlyList<string>? labels = null)
    {
        var completion = ExecutionResult.Success(RuntimeValue.Undefined);
        while ((await ctx.EvaluateExprAsync(whileStmt.Condition)).IsTruthy())
        {
            // Check vm timeout token on each loop iteration
            ThrowIfExecutionCancelled();

            var result = await ctx.ExecuteStmtAsync(whileStmt.Body);
            result = UpdateLoopCompletion(ref completion, result);
            var (shouldBreak, shouldContinue, abruptResult) = HandleLoopResult(result, labels);
            if (shouldBreak) return completion;
            if (shouldContinue) continue;
            if (abruptResult.HasValue) return abruptResult.Value;

            // Process any pending timer callbacks. Timer threads enqueue callbacks
            // and we execute them here, avoiding thread scheduling issues on macOS.
            ProcessPendingCallbacks(processMicrotasks: false);
        }
        return completion;
    }

    /// <summary>
    /// Do-while loop for evaluators that may suspend. The body runs
    /// at least once before the condition is tested.
    /// </summary>
    private async ValueTask<ExecutionResult> ExecuteDoWhileCore(
        IEvaluationContext ctx,
        Stmt.DoWhile doWhileStmt,
        IReadOnlyList<string>? labels = null)
    {
        var completion = ExecutionResult.Success(RuntimeValue.Undefined);
        do
        {
            ThrowIfExecutionCancelled();
            var result = await ctx.ExecuteStmtAsync(doWhileStmt.Body);
            result = UpdateLoopCompletion(ref completion, result);
            var (shouldBreak, shouldContinue, abruptResult) = HandleLoopResult(result, labels);
            if (shouldBreak) return completion;
            if (shouldContinue) continue;
            if (abruptResult.HasValue) return abruptResult.Value;
            // Process any pending timer callbacks
            ProcessPendingCallbacks(processMicrotasks: false);
        } while ((await ctx.EvaluateExprAsync(doWhileStmt.Condition)).IsTruthy());
        return completion;
    }

    private static ExecutionResult UpdateLoopCompletion(ref ExecutionResult completion, ExecutionResult result)
    {
        result = result.UpdateEmpty(completion);
        completion = ExecutionResult.Success(result.Value);
        return result;
    }

    /// <summary>
    /// Core loop result handling logic, shared between sync and async loop execution.
    /// Processes ExecutionResult to determine break, continue, or propagation behavior.
    /// </summary>
    /// <param name="result">The execution result from the loop body.</param>
    /// <param name="labels">
    /// The labels that directly wrap this loop (empty/null for an unlabeled loop). A labeled
    /// break/continue is handled here only when its target is one of these.
    /// </param>
    /// <returns>A tuple indicating: (shouldBreak, shouldContinue, abruptResultToPropagate).</returns>
    private (bool shouldBreak, bool shouldContinue, ExecutionResult? abruptResult)
        HandleLoopResult(ExecutionResult result, IReadOnlyList<string>? labels)
    {
        if (result.Type == ExecutionResult.ResultType.Break &&
            TargetsThisLoop(result.TargetLabel, labels))
            return (true, false, null);
        if (result.Type == ExecutionResult.ResultType.Continue &&
            TargetsThisLoop(result.TargetLabel, labels))
            return (false, true, null);
        if (result.IsAbrupt)
            return (false, false, result);
        return (false, false, null);
    }

    /// <summary>
    /// True when an unlabeled break/continue (targets the innermost loop) or a labeled one whose
    /// target is among the labels wrapping this loop. A non-matching labeled target propagates.
    /// </summary>
    private static bool TargetsThisLoop(string? targetLabel, IReadOnlyList<string>? labels)
    {
        if (targetLabel == null) return true;
        if (labels == null) return false;
        for (int i = 0; i < labels.Count; i++)
            if (labels[i] == targetLabel) return true;
        return false;
    }

    /// <summary>
    /// Labels parked by <see cref="ExecuteLabeledStatement"/> for the loop it directly wraps.
    /// The loop drains these at entry via <see cref="TakePendingLoopLabels"/> and treats a
    /// <c>continue</c>/<c>break</c> to any of them as targeting itself, running the loop's own
    /// step (a for's increment, a while's re-test) instead of restarting it from scratch — which
    /// for a <c>for</c> would re-run the initializer forever (#558).
    /// </summary>
    private readonly List<string> _pendingLoopLabels = new();

    private static readonly string[] _noLoopLabels = [];

    /// <summary>Returns the labels parked for the loop now being entered, and clears them.</summary>
    private string[] TakePendingLoopLabels()
    {
        if (_pendingLoopLabels.Count == 0) return _noLoopLabels;
        var labels = _pendingLoopLabels.ToArray();
        _pendingLoopLabels.Clear();
        return labels;
    }

    /// <summary>
    /// Translates a host exception to a guest error value.
    /// Shared between sync and async try/catch handling.
    /// </summary>
    /// <param name="ex">The host exception to translate.</param>
    /// <returns>The guest error value (ThrowException value, NodeError object, or message string).</returns>
    internal object? TranslateException(Exception ex)
    {
        if (ex is ThrowException tex)
            return tex.Value;

        if (ex is SharpTSPromiseRejectedException rex)
            return rex.Reason;

        if (ex is AggregateException agg && agg.InnerException is SharpTSPromiseRejectedException innerRex)
            return innerRex.Reason;

        // Preserve nominal provenance across function results without turning an
        // uncaught host failure into a guest throw. Catch/rejection binding unwraps it.
        if (ex is StructuredClone.DataCloneError cloneError)
            return new HostDataCloneErrorValue(cloneError);

        if (ex is NodeError nodeError)
            return new SharpTSObject(new Dictionary<string, object?>
            {
                ["name"] = "Error",
                ["message"] = nodeError.Message,
                ["code"] = nodeError.Code,
                ["syscall"] = nodeError.Syscall,
                ["path"] = nodeError.Path,
                ["errno"] = nodeError.Errno.HasValue ? (double)nodeError.Errno.Value : null
            });

        // Host exceptions surface as their raw message string. Built-ins signal JS errors
        // via `throw new Exception("RangeError: ...")`, but the typed-error synthesis is
        // deferred to CoerceCaughtValueForBinding — applied only when a value is bound to a
        // guest `catch` parameter (#694). Doing it here instead would also convert errors
        // on the *propagation* path, where ThrowException.FromResult relies on host errors
        // staying strings so an uncaught strict-mode/internal error keeps propagating to the
        // host as a plain Exception rather than becoming a top-level-swallowed guest throw.
        return ex.Message;
    }

    /// <summary>
    /// Known JS error-name prefixes that built-ins prepend to host <see cref="Exception"/>
    /// messages (e.g. "RangeError: ..."). Used by <see cref="CoerceCaughtValueForBinding"/>
    /// to reconstruct a typed guest error when one is caught (#694). AggregateError is
    /// intentionally excluded — it requires an errors array, not a bare message.
    /// </summary>
    private static readonly (string Prefix, string Name)[] JsErrorMessagePrefixes =
    {
        ("TypeError: ", "TypeError"),
        ("RangeError: ", "RangeError"),
        ("ReferenceError: ", "ReferenceError"),
        ("SyntaxError: ", "SyntaxError"),
        ("EvalError: ", "EvalError"),
        ("URIError: ", "URIError"),
    };

    /// <summary>
    /// Coerces a HOST-exception message about to be bound to a guest <c>catch</c> parameter
    /// (#694). Built-ins signal JS errors as host exceptions whose message carries a
    /// "&lt;Name&gt;Error: " prefix (optionally inside a "Runtime Error: " wrapper);
    /// <see cref="TranslateException"/> surfaces these as the raw message string. When guest
    /// code catches one, present it as the matching typed Error so <c>instanceof</c>,
    /// <c>.name</c>, and <c>.message</c> hold — parity with compiled mode, which throws a
    /// real <c>$RangeError</c>/<c>$TypeError</c>/etc. Non-prefixed strings and non-string
    /// values pass through unchanged.
    /// </summary>
    /// <remarks>
    /// Invoked by <see cref="HandleCatchBlock"/>/<c>Core</c> ONLY when the caught value came
    /// from a translated host <see cref="Exception"/> (<c>fromHostException</c>); a genuine
    /// guest <c>throw value</c> is bound verbatim and never re-typed, so a guest
    /// <c>throw "TypeError: x"</c> stays the exact string (matching JS). Coercion is confined
    /// to the catch binding, never the propagation path: an UNcaught host error must stay a
    /// string so <see cref="ThrowException.FromResult"/> surfaces it to the host as a plain
    /// <see cref="Exception"/> (e.g. an uncaught strict-mode violation).
    /// Cross-boundary identity is preserved too: a guest string thrown ACROSS a host frame
    /// (callback/interop/Promise executor) is carried by <see cref="ThrowException.FromResult"/>
    /// as a <see cref="ThrowException"/> (not a flattened plain <see cref="Exception"/>) whenever
    /// the originating <see cref="Execution.ExecutionResult"/> was a guest throw
    /// (<see cref="Execution.ExecutionResult.FromGuestThrow"/>), so the re-catch derives
    /// <c>fromHostException:false</c> from the exception kind and binds it verbatim — never
    /// re-coerced.
    /// </remarks>
    internal object? CoerceCaughtValueForBinding(object? value)
        => value is HostDataCloneErrorValue cloneError
            ? cloneError.CreateGuestError()
            : value is string s && TryCreateGuestErrorFromMessage(s) is { } typedError
                ? typedError
                : value;

    /// <summary>
    /// If <paramref name="message"/> begins with a known JS error-name prefix
    /// (e.g. "RangeError: "), returns the matching guest <see cref="SharpTSError"/>
    /// carrying the remainder as its message; otherwise returns <c>null</c> (#694).
    /// </summary>
    private static SharpTSError? TryCreateGuestErrorFromMessage(string? message)
    {
        if (message is null) return null;

        // Internal runtime errors carry a "Runtime Error: " wrapper (undefined-variable
        // access, BigInt range violations, ...) — sometimes around a real JS error name
        // (e.g. "Runtime Error: TypeError: ..."). Strip the wrapper so the inner name is
        // recognised; a wrapper with no inner JS name still becomes a generic Error so guest
        // `catch` observes an `instanceof Error` with `.message`, matching JS (where the
        // runtime never throws a bare string). Non-wrapped, non-prefixed strings pass through.
        const string runtimePrefix = "Runtime Error: ";
        bool hadRuntimePrefix = message.StartsWith(runtimePrefix, StringComparison.Ordinal);
        var body = hadRuntimePrefix ? message.Substring(runtimePrefix.Length) : message;

        foreach (var (prefix, name) in JsErrorMessagePrefixes)
        {
            if (body.StartsWith(prefix, StringComparison.Ordinal))
            {
                var detail = body.Substring(prefix.Length);
                return ErrorBuiltIns.CreateError(name, new List<object?> { detail });
            }
        }

        // An unprefixed message is left as a bare string on purpose: generator and
        // async-generator rejection paths ferry a guest-thrown *value* across a host frame
        // as an Exception whose Message is that value, so blanket-wrapping here would
        // re-type `gen.throw("boom")` into `Error: boom`. Built-ins that mean to raise a
        // JS error prefix the name (or throw ThrowException directly) instead.
        return hadRuntimePrefix
            ? ErrorBuiltIns.CreateError("Error", new List<object?> { body })
            : null;
    }

    /// <summary>
    /// Executes a 'using' or 'await using' declaration.
    /// Acquires the disposer before initializing the binding and retains it until scope exit.
    /// </summary>
    private ExecutionResult ExecuteUsingDeclaration(Stmt.Using usingStmt) =>
        ExecuteUsingDeclarationCore(_syncContext, usingStmt).GetAwaiter().GetResult();

    private async ValueTask<ExecutionResult> ExecuteUsingDeclarationCore(IEvaluationContext context, Stmt.Using usingStmt)
    {
        UsingTracker tracker = GetUsingTracker();

        foreach (var binding in usingStmt.Bindings)
        {
            object? resource = (await context.EvaluateExprAsync(binding.Initializer)).ToObject();

            // Acquisition can invoke a getter or throw. Keep the lexical binding
            // uninitialized until that operation has completed successfully.
            tracker.Add(resource, usingStmt.IsAsync);

            // Define variable in the current scope
            if (binding.Name != null)
            {
                _environment.Define(binding.Name.Lexeme, resource);
            }
        }

        return ExecutionResult.Success();
    }

    /// <summary>
    /// Captures and validates the actual disposal method without invoking it.
    /// </summary>
    /// <param name="resource">The resource to dispose.</param>
    /// <param name="isAsync">True for Symbol.asyncDispose, false for Symbol.dispose.</param>
    private (ISharpTSCallable? Method, bool AwaitResult) AcquireUsingDisposeMethod(object? resource, bool isAsync)
    {
        if (resource == null || resource is SharpTSUndefined)
            return (null, false);

        var symbol = isAsync ? SharpTSSymbol.AsyncDispose : SharpTSSymbol.Dispose;
        object? disposeMethod = GetSymbolPropertyValue(resource, symbol);
        bool awaitResult = isAsync;
        if (isAsync && disposeMethod is null or SharpTSUndefined)
        {
            disposeMethod = GetSymbolPropertyValue(resource, SharpTSSymbol.Dispose);
            // Async-from-sync disposal does not await a synchronous method's result.
            awaitResult = false;
        }

        if (disposeMethod is ISharpTSCallable callable &&
            disposeMethod is not SharpTSProxy { IsCallable: false })
            return (callable, awaitResult);
        if (disposeMethod is null or SharpTSUndefined &&
            (resource is IDisposable || isAsync && resource is IAsyncDisposable))
            return (null, false);
        throw new ThrowException(new SharpTSTypeError("Resource disposal method must be callable"));
    }

    /// <summary>Invokes the acquired method with its original resource receiver.</summary>
    private void DisposeResource(object? resource, ISharpTSCallable? disposeMethod, bool isAsync, bool awaitResult)
    {
        if (resource == null || resource is SharpTSUndefined)
            return;

        if (disposeMethod == null)
        {
            // No dispose method found - check for .NET IDisposable as fallback
            if (resource is IDisposable disposable)
            {
                disposable.Dispose();
                return;
            }
            if (isAsync && resource is IAsyncDisposable asyncDisposable)
            {
                asyncDisposable.DisposeAsync().AsTask().GetAwaiter().GetResult();
                return;
            }
            // Registration admitted only these actual CLR fallback interfaces.
            return;
        }

        object? result = FunctionBuiltIns.CallWithThis(this, disposeMethod, resource, []);

        // Wait for async disposal to complete
        if (awaitResult)
        {
            if (result is SharpTSPromise promise)
            {
                promise.Task.GetAwaiter().GetResult();
            }
            else if (result is Task task)
            {
                task.GetAwaiter().GetResult();
            }
        }
    }

    /// <summary>
    /// Internal wrapper for Execute that allows evaluation contexts to dispatch statements.
    /// </summary>
    /// <param name="stmt">The statement to execute.</param>
    /// <returns>The execution result.</returns>
    internal ExecutionResult ExecuteStatement(Stmt stmt) => Execute(stmt);

    /// <summary>
    /// Internal async wrapper for statement execution.
    /// Uses DispatchStmtAsync which falls back to sync handlers when no async handler exists.
    /// </summary>
    /// <param name="stmt">The statement to execute.</param>
    /// <returns>A task containing the execution result.</returns>
    internal async ValueTask<ExecutionResult> ExecuteStatementAsync(Stmt stmt)
    {
        DebugController?.OnSafePoint(this, stmt, _environment, _currentModule);
        return await DispatchStmtAsync(stmt);
    }

    /// <summary>
    /// Dispatches a statement to the appropriate execution handler.
    /// </summary>
    /// <param name="stmt">The statement AST node to execute.</param>
    /// <remarks>
    /// Handles all statement types including control flow (if, while, for, switch),
    /// declarations (var, function, class, enum), and control transfer (return, break, continue, throw).
    /// Control flow uses <see cref="ExecutionResult"/> for non-local jumps.
    /// </remarks>
    private ExecutionResult Execute(Stmt stmt)
    {
        DebugController?.OnSafePoint(this, stmt, _environment, _currentModule);
        return DispatchStmt(stmt);
    }

    // Statement handlers - called by the dispatch switch

    internal ExecutionResult VisitBlock(Stmt.Block block)
    {
        var parent = _environment;
        if (block.TryGetSimpleLexicalBinding(out var binding))
        {
            var environment = binding is null ? parent
                : RuntimeEnvironment.CreateSingleLexicalScope(parent, binding.Lexeme);
            return ExecuteBlock(block.Statements, environment, prepareDeclarations: false);
        }
        if (LexicalDeclarationBindings.GetSmallLayout(block) is { } layout)
            return ExecuteBlock(block.Statements, new RuntimeEnvironment.SmallLexicalScope(parent, layout),
                prepareDeclarations: false);
        return ExecuteBlock(block.Statements, new RuntimeEnvironment(parent));
    }

    private RuntimeEnvironment GetBlockEnvironment(Stmt.Block block) =>
        block.RequiresLexicalScope ? new RuntimeEnvironment(_environment) : _environment;

    internal ExecutionResult VisitLabeledStatement(Stmt.LabeledStatement labeledStmt) =>
        ExecuteLabeledStatement(labeledStmt);

    internal ExecutionResult VisitSequence(Stmt.Sequence seq)
    {
        if (TryExecuteFixedArrayBinding(seq)) return ExecutionResult.Success();

        // Execute in current scope (no new environment)
        var completion = ExecutionResult.Success();
        foreach (var s in seq.Statements)
        {
            var result = Execute(s).UpdateEmpty(completion);
            if (result.IsAbrupt) return result;
            completion = result;
        }
        return completion;
    }

    internal ExecutionResult VisitExpression(Stmt.Expression exprStmt)
    {
        var value = EvaluateRV(exprStmt.Expr);
        return exprStmt.HasEmptyCompletion ? ExecutionResult.Success() : ExecutionResult.Success(value);
    }

    internal ExecutionResult VisitIf(Stmt.If ifStmt)
    {
        if (EvaluateRV(ifStmt.Condition).IsTruthy())
        {
            return Execute(ifStmt.ThenBranch).UpdateEmpty(ExecutionResult.Success(RuntimeValue.Undefined));
        }
        else if (ifStmt.ElseBranch != null)
        {
            return Execute(ifStmt.ElseBranch).UpdateEmpty(ExecutionResult.Success(RuntimeValue.Undefined));
        }
        return ExecutionResult.Success(RuntimeValue.Undefined);
    }

    internal ExecutionResult VisitWhile(Stmt.While loop)
        => ExecuteWhileSync(loop.Condition, loop.Body, bodyFirst: false);

    internal ExecutionResult VisitDoWhile(Stmt.DoWhile loop)
        => ExecuteWhileSync(loop.Condition, loop.Body, bodyFirst: true);

    private ExecutionResult ExecuteWhileSync(Expr condition, Stmt body, bool bodyFirst)
    {
        var labels = TakePendingLoopLabels();
        var completion = ExecutionResult.Success(RuntimeValue.Undefined);
        if (!bodyFirst && !EvaluateRV(condition).IsTruthy()) return completion;
        do
        {
            ThrowIfExecutionCancelled();
            var result = UpdateLoopCompletion(ref completion, Execute(body));
            if (result.IsAbrupt)
            {
                var (shouldBreak, shouldContinue, abruptResult) = HandleLoopResult(result, labels);
                if (shouldBreak) break;
                if (shouldContinue) continue;
                if (abruptResult.HasValue) return abruptResult.Value;
            }
            if (HasPendingLoopCallbacks)
                ProcessPendingCallbacks(processMicrotasks: false);
        } while (EvaluateRV(condition).IsTruthy());
        return completion;
    }

    internal ExecutionResult VisitFor(Stmt.For forStmt)
    {
        // Drain labels parked by an enclosing labeled statement before running the initializer,
        // so `continue <label>`/`break <label>` resolve to this loop (#558).
        var labels = TakePendingLoopLabels();
        return ExecuteForSync(forStmt, labels);
    }

    internal bool CanOmitSynchronousScope => !_isDisposed && DebugController is null && !HasPendingLoopCallbacks
        && _vmEvaluation is null && !_vmTimeoutToken.CanBeCanceled && !_workerTerminationToken.CanBeCanceled;

    internal ExecutionResult ResumeNumericGeneratorLoop(NumericGeneratorRange cursor)
    {
        // Reconstitute the lexical binding at its suspended yield. Original statements
        // and their source locations drive all subsequent iterations on the worker.
        try { return ExecuteForSync(cursor.Loop, labels: null, cursor.Current); }
        catch (GeneratorReturnException ex) { return ExecutionResult.Return(RuntimeValue.FromBoxed(ex.Value)); }
        catch (Exception ex) when (ex is not WorkerTerminatedException)
        {
            return ExecutionResult.Throw(TranslateException(ex), fromGuestThrow: ex is ThrowException);
        }
    }

    // A literal initializer cannot observe the reserved counter slot.
    // Keep the normal environment identity for closures and per-step copies.
    private RuntimeEnvironment CreateForEnvironment(Stmt.For forStmt)
        => forStmt.Initializer is Stmt.Var { IsVar: false, IsDeclare: false,
            Initializer: Expr.Literal { Value: double }, Name: { IsGeneratedTemporary: false } counterName }
            ? RuntimeEnvironment.CreateSingleLexicalScope(_environment, counterName.Lexeme)
            : new(_environment);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private ExecutionResult ExecuteForSync(
        Stmt.For forStmt,
        IReadOnlyList<string>? labels,
        double? suspendedCounter = null)
    {
        var completion = ExecutionResult.Success(RuntimeValue.Undefined);
        RuntimeEnvironment loopEnv = CreateForEnvironment(forStmt);
        using (PushScope(loopEnv))
        {
            if (suspendedCounter is double current)
            {
                var counter = (Stmt.Var)forStmt.Initializer!;
                loopEnv.Define(counter.Name.Lexeme, RuntimeValue.FromNumber(current));
                EvaluateRV(forStmt.Increment!);
                if (HasPendingLoopCallbacks)
                    ProcessPendingCallbacks(processMicrotasks: false);
            }
            else if (forStmt.Initializer is not null)
                Execute(forStmt.Initializer);

            List<string>? perIterationNames =
                CollectPerIterationBindings(forStmt.Initializer);
            if (perIterationNames is not null
                && !ForLoopAnalyzer.RequiresPerIterationEnvironment(
                    forStmt, perIterationNames))
                perIterationNames = null;
            if (perIterationNames is not null)
                CreatePerIterationEnvironment(loopEnv, perIterationNames);
            else if (suspendedCounter is null)
            {
                // Do not pass completion by reference here. It needs to stay
                // enregisterable throughout the ordinary loop below.
                bool finished = TryExecuteNumericLoop(forStmt, out var last);
                completion = ExecutionResult.Success(last);
                if (finished) return completion;
            }

            while (forStmt.Condition is null
                || EvaluateRV(forStmt.Condition).IsTruthy())
            {
                ThrowIfExecutionCancelled();
                ExecutionResult result = UpdateLoopCompletion(ref completion, Execute(forStmt.Body));
                if (result.IsAbrupt)
                {
                    var (shouldBreak, _, abruptResult) = HandleLoopResult(result, labels);
                    if (shouldBreak) break;
                    if (abruptResult.HasValue) return abruptResult.Value;
                }

                if (perIterationNames is not null)
                    CreatePerIterationEnvironment(loopEnv, perIterationNames);
                // Route the common i++ / i-- step directly to its normal visitor.
                // It still resolves the live operand after the per-iteration scope change.
                if (forStmt.Increment is Expr.PostfixIncrement postfix)
                    VisitPostfixIncrement(postfix);
                else if (forStmt.Increment is { } increment)
                    EvaluateRV(increment);
                if (HasPendingLoopCallbacks)
                    ProcessPendingCallbacks(processMicrotasks: false);
            }

            return completion;
        }
    }

    /// <summary>
    /// Async C-style for loop. Simple counter expressions cannot suspend,
    /// but still read the live bindings after each await or continue.
    /// </summary>
    private async ValueTask<ExecutionResult> ExecuteForCore(IEvaluationContext ctx, Stmt.For forStmt, IReadOnlyList<string>? labels)
    {
        var completion = ExecutionResult.Success(RuntimeValue.Undefined);
        RuntimeEnvironment loopEnv = CreateForEnvironment(forStmt);
        using (PushScope(loopEnv))
        {
            // Execute initializer once (defines loop variable in loopEnv)
            if (forStmt.Initializer != null)
                await ctx.ExecuteStmtAsync(forStmt.Initializer);
            // ECMA-262 13.7.4: a `for (let/const …)` loop gives each iteration its
            // own bindings for the loop variables, so closures created in different
            // iterations capture distinct values (#633). `var`/expression
            // initializers share a single binding and keep the no-copy fast path.
            var perIterationNames = CollectPerIterationBindings(forStmt.Initializer);
            if (perIterationNames != null
                && !ForLoopAnalyzer.RequiresPerIterationEnvironment(
                    forStmt, perIterationNames))
                perIterationNames = null;
            if (perIterationNames != null)
                CreatePerIterationEnvironment(loopEnv, perIterationNames);
            var simpleTest = forStmt.Condition as Expr.Binary;
            if (simpleTest is not { Left: Expr.Variable, Right: Expr.Variable or Expr.Literal })
                simpleTest = null;
            while (forStmt.Condition is null || (simpleTest is not null
                ? EvaluateBinary(simpleTest) : await ctx.EvaluateExprAsync(forStmt.Condition)).IsTruthy())
            {
                ThrowIfExecutionCancelled();
                var result = await ctx.ExecuteStmtAsync(forStmt.Body);
                result = UpdateLoopCompletion(ref completion, result);
                if (result.IsAbrupt)
                {
                    var (shouldBreak, _, abruptResult) = HandleLoopResult(result, labels);
                    if (shouldBreak) break;
                    if (abruptResult.HasValue) return abruptResult.Value;
                }
                // Normal completion and continue both create the next binding before incrementing.
                if (perIterationNames != null)
                    CreatePerIterationEnvironment(loopEnv, perIterationNames);
                if (forStmt.Increment is Expr.PostfixIncrement { Operand: Expr.Variable } postfix)
                    VisitPostfixIncrement(postfix);
                else if (forStmt.Increment != null)
                    await ctx.EvaluateExprAsync(forStmt.Increment);
                // Process any pending timer callbacks
                if (HasPendingLoopCallbacks)
                    ProcessPendingCallbacks(processMicrotasks: false);
            }
            return completion;
        }
    }

    /// <summary>
    /// Returns the variable names a <c>for</c> initializer binds that require a
    /// fresh binding per iteration (ECMA-262 13.7.4): <c>let</c>/<c>const</c>
    /// declarations. Returns <c>null</c> for <c>var</c> or expression
    /// initializers, which share a single binding across the whole loop.
    /// </summary>
    private static List<string>? CollectPerIterationBindings(Stmt? initializer)
    {
        switch (initializer)
        {
            // `let`/`const` in a for-initializer parse to Stmt.Var with IsVar=false.
            case Stmt.Var v when !v.IsVar:
                return [v.Name.Lexeme];
            case Stmt.Const c:
                return [c.Name.Lexeme];
            // Multi-declarator initializers (`for (let i = 0, j = 10; …)`).
            case Stmt.Sequence seq:
                List<string>? names = null;
                foreach (var s in seq.Statements)
                {
                    var sub = CollectPerIterationBindings(s);
                    if (sub != null) (names ??= []).AddRange(sub);
                }
                return names;
            default:
                return null;
        }
    }

    /// <summary>
    /// ECMA-262 13.7.4.8 CreatePerIterationEnvironment: copies the current value
    /// of each loop variable into a fresh environment that is a sibling of the
    /// loop environment (same enclosing scope, so the resolver's static scope
    /// distances stay valid) and makes it the active scope. Closures created in
    /// the next iteration capture this distinct binding rather than a shared slot.
    /// </summary>
    private void CreatePerIterationEnvironment(RuntimeEnvironment loopEnv, List<string> names)
    {
        var iterationEnv = new RuntimeEnvironment(loopEnv.Enclosing);
        foreach (var name in names)
            iterationEnv.Define(name, _environment.GetAt(0, name));
        _environment = iterationEnv;
    }

    internal ExecutionResult VisitForOf(Stmt.ForOf forOf) => ExecuteForOf(forOf);

    internal ExecutionResult VisitForIn(Stmt.ForIn forIn) => ExecuteForIn(forIn);

    internal ExecutionResult VisitBreak(Stmt.Break breakStmt) =>
        ExecutionResult.Break(breakStmt.Label?.Lexeme);

    internal ExecutionResult VisitContinue(Stmt.Continue continueStmt) =>
        ExecutionResult.Continue(continueStmt.Label?.Lexeme);

    internal ExecutionResult VisitSwitch(Stmt.Switch switchStmt) => ExecuteSwitch(switchStmt);

    internal ExecutionResult VisitTryCatch(Stmt.TryCatch tryCatch) => ExecuteTryCatch(tryCatch);

    internal ExecutionResult VisitThrow(Stmt.Throw throwStmt) =>
        ExecutionResult.Throw(EvaluateRV(throwStmt.Value));

    internal ExecutionResult VisitVar(Stmt.Var varStmt)
    {
        if (varStmt.IsDeclare) return ExecutionResult.Success();
        // Eval has already instantiated this var in its variable environment.
        // The initializer resolves a reference in the current lexical environment,
        // which may bind the name to a nearer simple catch parameter.
        if (_environment.IsEvalScope && varStmt.IsVar)
        {
            if (varStmt.Initializer is null) return ExecutionResult.Success();
            if (!varStmt.Name.IsGeneratedTemporary)
            {
                EvaluateAssign(new Expr.Assign(varStmt.Name, varStmt.Initializer, IsVarRedeclaration: true));
                return ExecutionResult.Success();
            }
        }
        RuntimeValue value = RuntimeValue.Undefined;
        if (varStmt.Initializer != null)
        {
            value = EvaluateVariableInitializerCore(_syncContext, varStmt.Initializer, varStmt.Name)
                .GetAwaiter().GetResult();
        }
        var target = varStmt.IsVar ? _environment.VarDeclarationTarget ?? _environment : _environment;
        if (target.TryDefineVmTemporary(varStmt.Name, value))
            return ExecutionResult.Success();
        if (varStmt.IsVar && target != _environment && target.IsGlobalVariableEnvironment
            && !target.IsDefinedLocally(varStmt.Name.Lexeme))
        {
            // Eval already instantiated the property. Only an initializer writes it.
            if (varStmt.Initializer is not null)
                WriteGlobalObjectVariable(target.VmGlobalObject ?? GlobalThis, varStmt.Name.Lexeme,
                    value, _environment.IsStrictMode);
            ObserveDiscardedReactionResult(value);
            return ExecutionResult.Success();
        }
        if (varStmt.IsVar && varStmt.Initializer is null && target.IsDefinedLocally(varStmt.Name.Lexeme))
            return ExecutionResult.Success();
        target.DefineRV(varStmt.Name.Lexeme, value);
        // The REPL retains its legacy initial publication; classic Interpret
        // bindings were registered at instantiation and already wrote through.
        if (varStmt.IsVar && target.Enclosing is null && !target.HasObjectBinding(varStmt.Name.Lexeme))
            GlobalThis.SetProperty(varStmt.Name.Lexeme, value.ToObject());
        ObserveDiscardedReactionResult(value);
        return ExecutionResult.Success();
    }

    internal ExecutionResult VisitConst(Stmt.Const constStmt)
    {
        // Const declarations always have an initializer (enforced by parser)
        RuntimeValue constValue = EvaluateVariableInitializerCore(_syncContext, constStmt.Initializer, constStmt.Name)
            .GetAwaiter().GetResult();
        _environment.DefineRV(constStmt.Name.Lexeme, constValue);
        ObserveDiscardedReactionResult(constValue);
        return ExecutionResult.Success();
    }

    internal ExecutionResult VisitFunction(Stmt.Function functionStmt)
    {
        // Skip overload signatures (no body) - they're type-checking only
        if (functionStmt.Body == null) return ExecutionResult.Success();
        // Skip if already hoisted
        if (_environment.IsDefinedLocally(functionStmt.Name.Lexeme)) return ExecutionResult.Success();
        if (functionStmt.IsGenerator && functionStmt.IsAsync)
        {
            // Async generator: async function* foo() { yield await ... }
            SharpTSAsyncGeneratorFunction asyncGenFunction = new(functionStmt, _environment, creationRealm: this);
            _environment.Define(functionStmt.Name.Lexeme, asyncGenFunction);
        }
        else if (functionStmt.IsGenerator)
        {
            SharpTSGeneratorFunction generatorFunction = new(functionStmt, _environment, creationRealm: this);
            _environment.Define(functionStmt.Name.Lexeme, generatorFunction);
        }
        else if (functionStmt.IsAsync)
        {
            SharpTSAsyncFunction asyncFunction = new(functionStmt, _environment);
            _environment.Define(functionStmt.Name.Lexeme, asyncFunction);
        }
        else
        {
            SharpTSFunction function = new(functionStmt, _environment);
            _environment.Define(functionStmt.Name.Lexeme, function);
        }
        return ExecutionResult.Success();
    }

    internal ExecutionResult VisitClass(Stmt.Class classStmt) =>
        VisitClassCore(_syncContext, classStmt).GetAwaiter().GetResult();

    private async ValueTask<ExecutionResult> VisitClassCore(IEvaluationContext ctx, Stmt.Class classStmt)
    {
        // @DotNetType declare class: bind a DotNet wrapper into the environment
        // instead of creating an empty SharpTSClass. Non-DotNet declare classes still
        // fall through and produce an empty SharpTSClass for type-only compatibility.
        if (classStmt.IsDeclare)
        {
            if (TryRegisterDotNetType(classStmt)) return ExecutionResult.Success();
        }

        object? superclass = null;
        SharpTSBuiltInConstructor? intrinsicPromiseParent = null;
        if (classStmt.SuperclassExpr != null)
        {
            superclass = (await ctx.EvaluateExprAsync(classStmt.SuperclassExpr)).ToObject();

            // `extends Array` (#233): the Array global is a constructor
            // singleton, not a SharpTSClass — substitute the SharpTSArrayClass
            // bridge so the class machinery (super(), method lookup,
            // instanceof) sees a real superclass.
            if (superclass is SharpTSArrayGlobal)
            {
                superclass = SharpTSArrayClass.ArrayBase;
            }

            // `extends Promise` (#242): same substitution for the Promise
            // constructor sentinel.
            if (superclass is SharpTSBuiltInConstructor { Name: BuiltInNames.Promise } promiseParent)
            {
                intrinsicPromiseParent = promiseParent;
                superclass = SharpTSPromiseClass.PromiseBase;
            }

            if (superclass is not SharpTSClass)
            {
                // Built-in constructors that don't have a class bridge yet
                // get a precise error instead of the generic
                // "Superclass must be a class".
                if (superclass is SharpTSBuiltInConstructor builtInCtor)
                {
                    throw new InterpreterException(
                        $"Class '{classStmt.Name.Lexeme}' cannot extend built-in '{builtInCtor.Name}': subclassing this built-in is not supported yet.");
                }
                throw new ThrowException(new SharpTSTypeError("Superclass must be a class constructor."));
            }
        }

        _environment.Define(classStmt.Name.Lexeme, null);

        if (classStmt.SuperclassExpr != null)
        {
            _environment = new RuntimeEnvironment(_environment);
            _environment.Define("super", superclass);
        }

        Dictionary<string, ISharpTSCallable> methods = [];
        Dictionary<string, ISharpTSCallable> staticMethods = [];
        Dictionary<string, object?> staticProperties = [];
        List<Stmt.Field> instanceFields = [];
        // ES2022 private class elements
        List<Stmt.Field> instancePrivateFields = [];
        Dictionary<string, ISharpTSCallable> privateMethods = [];
        Dictionary<string, object?> staticPrivateFields = [];
        Dictionary<string, ISharpTSCallable> staticPrivateMethods = [];

        // Process fields: collect instance fields, defer static field initialization if using StaticInitializers
        // Declare fields are type-only and never enter runtime field storage.
        bool hasStaticInitializers = classStmt.StaticInitializers != null && classStmt.StaticInitializers.Count > 0;

        // Evaluate every computed key exactly once, in source order, before
        // applying static values or symbol-keyed methods and accessors.
        var computedMemberKeys = new Dictionary<Expr, object?>(System.Collections.Generic.ReferenceEqualityComparer.Instance);
        foreach (var key in Compilation.ClassDefinitionExpressions.MemberKeys(
            classStmt.Fields.Where(field => !field.IsDeclare), classStmt.Methods, classStmt.Accessors))
        {
            object? value = (await ctx.EvaluateExprAsync(key)).ToObject();
            computedMemberKeys[key] = ToPropertyKey(value);
        }

        foreach (Stmt.Field field in classStmt.Fields)
        {
            if (field.IsDeclare) continue;
            if (field.IsPrivate)
            {
                // ES2022 private fields
                if (field.IsStatic)
                {
                    if (!hasStaticInitializers)
                    {
                        // Old behavior: evaluate immediately
                        object? fieldValue = field.Initializer != null
                            ? EvaluateEarlyStaticInitializer(field.Initializer)
                            : SharpTSUndefined.Instance;
                        staticPrivateFields[field.Name.Lexeme] = fieldValue;
                    }
                    else staticPrivateFields[field.Name.Lexeme] = SharpTSUndefined.Instance;
                }
                else
                {
                    // Collect instance private fields - they'll be initialized when instances are created
                    instancePrivateFields.Add(field);
                }
            }
            else if (field.IsStatic)
            {
                if (!hasStaticInitializers)
                {
                    // Old behavior: evaluate immediately
                    object? fieldValue = field.Initializer != null
                        ? EvaluateEarlyStaticInitializer(field.Initializer)
                        : SharpTSUndefined.Instance;
                    staticProperties[field.Name.Lexeme] = fieldValue;
                }
                // else: will be evaluated via StaticInitializers with proper 'this' binding
            }
            else
            {
                // Collect instance fields - they'll be initialized when instances are created
                instanceFields.Add(field.ComputedKey == null ? field
                    : field with { ComputedKey = new Expr.Literal(computedMemberKeys[field.ComputedKey]) });
            }
        }

        List<ClassMemberDefinition> memberDefinitions = [];
        List<(int Position, ISharpTSCallable Function, bool? IsGetter)>? constructorProperties = null;

        // Separate static and instance methods (skip overload signatures with no body)
        foreach (Stmt.Function method in classStmt.Methods.Where(m => m.Body != null))
        {
            // Create the appropriate function type based on async/generator flags
            ISharpTSCallable func;
            if (method.IsGenerator && method.IsAsync)
                func = new SharpTSAsyncGeneratorFunction(method, _environment, creationRealm: this);
            else if (method.IsAsync)
                func = new SharpTSAsyncFunction(method, _environment);
            else if (method.IsGenerator)
                func = new SharpTSGeneratorFunction(method, _environment, creationRealm: this);
            else
                func = new SharpTSFunction(method, _environment, isConstructible: false);

            // Computed method keys (`[Symbol.iterator]()`, `[expr]()`) are evaluated at
            // class-definition time, like computed field keys and accessors. Symbol keys land
            // in the symbol-method table; other keys fold to a string-named method.
            if (method.ComputedKey != null)
            {
                object? key = computedMemberKeys[method.ComputedKey];
                if (key is SharpTSSymbol symbolKey)
                {
                    memberDefinitions.Add(new(method.Name.SourceOrderOffset, symbolKey, func, method.IsStatic, null));
                    continue;
                }
                string keyStr = PropertyKeyConverter.ToPropertyKeyString(key);
                SharpTSClass.SetComputedMethodName(func, keyStr);
                if (!method.IsStatic && keyStr == "constructor")
                {
                    (constructorProperties ??= []).Add((method.Name.SourceOrderOffset, func, null));
                    continue;
                }
                (method.IsStatic ? staticMethods : methods)[keyStr] = func;
                memberDefinitions.Add(new(method.Name.SourceOrderOffset, keyStr, func, method.IsStatic, null));
                continue;
            }

            if (method.IsPrivate)
            {
                // ES2022 private methods
                if (method.IsStatic)
                {
                    staticPrivateMethods[method.Name.Lexeme] = func;
                }
                else
                {
                    privateMethods[method.Name.Lexeme] = func;
                }
            }
            else if (method.IsStatic)
            {
                staticMethods[method.Name.Lexeme] = func;
                memberDefinitions.Add(new(method.Name.SourceOrderOffset, method.Name.Lexeme, func, true, null));
            }
            else
            {
                methods[method.Name.Lexeme] = func;
                if (method.Name.Lexeme != "constructor")
                    memberDefinitions.Add(new(method.Name.SourceOrderOffset, method.Name.Lexeme, func, false, null));
            }
        }

        // Create accessor functions
        Dictionary<string, SharpTSFunction> getters = [];
        Dictionary<string, SharpTSFunction> setters = [];
        Dictionary<string, SharpTSFunction> staticGetters = [];
        Dictionary<string, SharpTSFunction> staticSetters = [];

        if (classStmt.Accessors != null)
        {
            foreach (var accessor in classStmt.Accessors)
            {
                // Create a synthetic function for the accessor
                var funcStmt = new Stmt.Function(
                    accessor.Name,
                    null,  // No type parameters for accessor
                    null,  // No this type annotation
                    accessor.SetterParam != null ? [accessor.SetterParam] : [],
                    accessor.Body,
                    accessor.ReturnType, IsStatic: accessor.IsStatic);

                SharpTSFunction func = new(funcStmt, _environment, isConstructible: false);
                bool isGetter = accessor.Kind.Type == TokenType.GET;

                // Computed accessor names (`get [Symbol.toStringTag]()`,
                // `static get [Symbol.species]()`) are evaluated at
                // class-definition time, like computed field keys.
                if (accessor.ComputedKey != null)
                {
                    object? key = computedMemberKeys[accessor.ComputedKey];
                    if (key is SharpTSSymbol symbolKey)
                    {
                        memberDefinitions.Add(new(accessor.Name.SourceOrderOffset, symbolKey, func, accessor.IsStatic, isGetter));
                        continue;
                    }
                    string keyStr = PropertyKeyConverter.ToPropertyKeyString(key);
                    if (!accessor.IsStatic && keyStr == "constructor")
                        (constructorProperties ??= []).Add((accessor.Name.SourceOrderOffset, func, isGetter));
                    if (isGetter) (accessor.IsStatic ? staticGetters : getters)[keyStr] = func;
                    else (accessor.IsStatic ? staticSetters : setters)[keyStr] = func;
                    if (accessor.IsStatic || keyStr != "constructor")
                        memberDefinitions.Add(new(accessor.Name.SourceOrderOffset, keyStr, func, accessor.IsStatic, isGetter));
                    continue;
                }

                var targetGet = accessor.IsStatic ? staticGetters : getters;
                var targetSet = accessor.IsStatic ? staticSetters : setters;
                if (!accessor.IsStatic && accessor.Name.Lexeme == "constructor")
                    (constructorProperties ??= []).Add((accessor.Name.SourceOrderOffset, func, isGetter));

                if (isGetter)
                {
                    targetGet[accessor.Name.Lexeme] = func;
                }
                else
                {
                    targetSet[accessor.Name.Lexeme] = func;
                }
                if (accessor.IsStatic || accessor.Name.Lexeme != "constructor")
                    memberDefinitions.Add(new(accessor.Name.SourceOrderOffset, accessor.Name.Lexeme, func, accessor.IsStatic, isGetter));
            }
        }

        var memberProperties = NormalizeClassMemberDefinitions(memberDefinitions, methods, staticMethods,
            getters, setters, staticGetters, staticSetters);

        // Process auto-accessors (TypeScript 4.9+)
        List<Stmt.AutoAccessor> instanceAutoAccessors = [];
        Dictionary<string, object?> staticAutoAccessors = [];

        if (classStmt.AutoAccessors != null)
        {
            foreach (var autoAccessor in classStmt.AutoAccessors)
            {
                if (autoAccessor.IsStatic)
                {
                    // Evaluate static auto-accessor initializer now
                    object? initValue = autoAccessor.Initializer != null
                        ? EvaluateEarlyStaticInitializer(autoAccessor.Initializer)
                        : null;
                    staticAutoAccessors[autoAccessor.Name.Lexeme] = initValue;
                }
                else
                {
                    // Collect instance auto-accessors for later initialization
                    instanceAutoAccessors.Add(autoAccessor);
                }
            }
        }

        // If the superclass is an Error type, create a SharpTSErrorClass so that
        // instances carry error fields (name, message, stack) and instanceof works.
        // Likewise an Array superclass produces a SharpTSArrayClass whose
        // instances are real arrays (#233), and a Promise superclass produces a
        // SharpTSPromiseClass whose instances are real promises (#242).
        SharpTSClass klass = superclass is SharpTSErrorClass errorSuper
            ? new SharpTSErrorClass(
                classStmt.Name.Lexeme,
                errorSuper,
                methods,
                staticMethods,
                staticProperties,
                getters,
                setters,
                classStmt.IsAbstract,
                instanceFields,
                instancePrivateFields,
                privateMethods,
                staticPrivateFields,
                staticPrivateMethods,
                instanceAutoAccessors.Count > 0 ? instanceAutoAccessors : null,
                staticAutoAccessors.Count > 0 ? staticAutoAccessors : null,
                staticGetters.Count > 0 ? staticGetters : null,
                staticSetters.Count > 0 ? staticSetters : null)
            : superclass is SharpTSArrayClass arraySuper
            ? new SharpTSArrayClass(
                classStmt.Name.Lexeme,
                arraySuper,
                methods,
                staticMethods,
                staticProperties,
                getters,
                setters,
                classStmt.IsAbstract,
                instanceFields,
                instancePrivateFields,
                privateMethods,
                staticPrivateFields,
                staticPrivateMethods,
                instanceAutoAccessors.Count > 0 ? instanceAutoAccessors : null,
                staticAutoAccessors.Count > 0 ? staticAutoAccessors : null,
                staticGetters.Count > 0 ? staticGetters : null,
                staticSetters.Count > 0 ? staticSetters : null)
            : superclass is SharpTSPromiseClass promiseSuper
            ? new SharpTSPromiseClass(
                classStmt.Name.Lexeme,
                promiseSuper,
                methods,
                staticMethods,
                staticProperties,
                getters,
                setters,
                classStmt.IsAbstract,
                instanceFields,
                instancePrivateFields,
                privateMethods,
                staticPrivateFields,
                staticPrivateMethods,
                instanceAutoAccessors.Count > 0 ? instanceAutoAccessors : null,
                staticAutoAccessors.Count > 0 ? staticAutoAccessors : null,
                staticGetters.Count > 0 ? staticGetters : null,
                staticSetters.Count > 0 ? staticSetters : null)
            : new SharpTSClass(
                classStmt.Name.Lexeme,
                (SharpTSClass?)superclass,
                methods,
                staticMethods,
                staticProperties,
                getters,
                setters,
                classStmt.IsAbstract,
                instanceFields,
                instancePrivateFields,
                privateMethods,
                staticPrivateFields,
                staticPrivateMethods,
                instanceAutoAccessors.Count > 0 ? instanceAutoAccessors : null,
                staticAutoAccessors.Count > 0 ? staticAutoAccessors : null,
                staticGetters.Count > 0 ? staticGetters : null,
                staticSetters.Count > 0 ? staticSetters : null);

        klass.BindPrivateMemberOwners();
        klass.InitializerEnvironment = _environment;
        if (klass is SharpTSPromiseClass promiseClass)
            promiseClass.IntrinsicParentConstructor = intrinsicPromiseParent;
        if (classStmt.Name.Lexeme == BuiltInNames.EventEmitter
            && Modules.Stdlib.Providers.EmbeddedStdlibProvider.TryExtractSpecifier(_currentModule?.Path ?? "") == "events")
            klass.NativeConstructionTarget = SharpTSEventEmitterConstructor.Instance;
        klass.OrderedInstanceFields = classStmt.Fields.Where(field => !field.IsStatic && !field.IsDeclare)
            .SelectMany(field => (field.IsPrivate ? instancePrivateFields : instanceFields)
                .Where(captured => captured.Name == field.Name)).ToList();
        InitializeClassInstanceKeyOrder(klass, memberDefinitions, classStmt.AutoAccessors);
        InstallInstanceConstructorProperties(klass, constructorProperties);

        InitializeClassStaticKeyOrder(klass, memberDefinitions, classStmt.AutoAccessors);
        InstallClassSymbolMembers(klass, memberProperties);

        // Execute static initializers in declaration order (if present)
        if (hasStaticInitializers)
        {
            // Create temporary environment with 'this' bound to the class
            // Also make the class name available so code like Foo.x works
            var staticEnv = new RuntimeEnvironment(_environment, strictMode: true)
                { PrivateClass = klass, StaticSuper = true };
            staticEnv.NewTarget = RuntimeValue.Undefined;
            staticEnv.ConstructionFrame = null;
            staticEnv.Define("this", klass);
            staticEnv.Define(classStmt.Name.Lexeme, klass);

            var prevEnv = _environment;
            _environment = staticEnv;

            try
            {
                foreach (var initializer in classStmt.StaticInitializers!)
                {
                    switch (initializer)
                    {
                        case Stmt.Field field when field.IsStatic && !field.IsDeclare:
                            object? fieldValue = field.Initializer != null
                                ? Evaluate(field.Initializer)
                                : SharpTSUndefined.Instance;
                            if (field.IsPrivate)
                                klass.InstallStaticPrivateField(field.Name.Lexeme, fieldValue);
                            else if (field.ComputedKey != null && computedMemberKeys[field.ComputedKey] is SharpTSSymbol symbol)
                                klass.DefineStaticSymbolProperty(symbol,
                                    new SharpTSPropertyDescriptor(fieldValue, writable: true,
                                        enumerable: true, configurable: true) { HasValue = true });
                            else
                                klass.InitializeStaticProperty(field.ComputedKey != null
                                    ? (string)computedMemberKeys[field.ComputedKey]! : field.Name.Lexeme, fieldValue);
                            break;

                        case Stmt.StaticBlock block:
                            ExecuteClassStaticBlock(block);
                            break;
                    }
                }
            }
            finally
            {
                _environment = prevEnv;
            }
        }

        // Apply decorators in the correct order
        klass = ApplyAllDecorators(classStmt, klass, methods, staticMethods, getters, setters);

        if (classStmt.SuperclassExpr != null)
        {
            _environment = _environment.Enclosing!;
        }

        _environment.Assign(classStmt.Name, klass);
        return ExecutionResult.Success();
    }

    private void ExecuteClassStaticBlock(Stmt.StaticBlock block)
    {
        // Every static block owns its lexical scope, even without a var loop head.
        // Reserve before creating closures so outer bindings cannot bypass its TDZ.
        bool ownsLoopVars = InterpreterVarDeclarations.CollectLoopHeads(block.Body).Count != 0;
        using ScopedEnvironment scope = PushScope(new RuntimeEnvironment(_environment));
        ReserveLexicalDeclarations(block.Body);
        // Static bodies are not parser-hoisted. Give direct var/loop bindings
        // their own initialized slots before closures can resolve a class self.
        foreach (var (name, isFunction) in ParameterBinder.InterpreterBodyVarDeclarations(block.Body))
            if (!isFunction && !_environment.IsDefinedLocally(name.Lexeme))
                _environment.Define(name.Lexeme, RuntimeValue.Undefined);
        if (ownsLoopVars)
        {
            HoistFunctionDeclarations(block.Body);
            HoistLocalLoopVarDeclarations(block.Body);
        }

        foreach (var statement in block.Body)
        {
            var result = Execute(statement);
            if (result.Type == ExecutionResult.ResultType.Throw)
                throw new InterpreterException($"Error in static block: {Stringify(result.Value.ToObject())}");
            // Return, break, continue are not allowed (validated by type checker).
        }
    }

    internal ExecutionResult VisitTypeAlias(Stmt.TypeAlias typeAlias) =>
        // Type-only declarations - compile-time only, no runtime effect
        ExecutionResult.Success();

    private static void InstallInstanceConstructorProperties(SharpTSClass klass,
        List<(int Position, ISharpTSCallable Function, bool? IsGetter)>? members)
    {
        if (members == null) return;
        foreach (var (_, function, isGetter) in members.OrderBy(member => member.Position))
        {
            klass.BindPrivateMemberOwner(function);
            if (isGetter == null)
            {
                klass.Prototype.DefineExtraProperty("constructor", SharpTSPropertyDescriptor.ForMethod(function));
                continue;
            }
            if (function is SharpTSFunction accessor)
                accessor.DefineProperty("name", new SharpTSPropertyDescriptor(
                    isGetter.Value ? "get constructor" : "set constructor",
                    writable: false, enumerable: false, configurable: true) { HasValue = true });
            var descriptor = new SharpTSPropertyDescriptor
            {
                Enumerable = false, HasEnumerable = true,
                Configurable = true, HasConfigurable = true,
            };
            if (isGetter.Value)
            {
                descriptor.Get = function; descriptor.RawGet = function; descriptor.HasGet = true;
            }
            else
            {
                descriptor.Set = function; descriptor.RawSet = function; descriptor.HasSet = true;
            }
            klass.Prototype.DefineExtraProperty("constructor", descriptor);
        }
    }

    internal ExecutionResult VisitInterface(Stmt.Interface iface) =>
        // Type-only declarations - compile-time only, no runtime effect
        ExecutionResult.Success();

    internal ExecutionResult VisitFileDirective(Stmt.FileDirective fileDirective) =>
        // Type-only declarations - compile-time only, no runtime effect
        ExecutionResult.Success();

    internal ExecutionResult VisitField(Stmt.Field field) =>
        // Class member declarations - handled within class processing, not executed directly
        ExecutionResult.Success();

    internal ExecutionResult VisitAccessor(Stmt.Accessor accessor) =>
        // Class member declarations - handled within class processing, not executed directly
        ExecutionResult.Success();

    internal ExecutionResult VisitAutoAccessor(Stmt.AutoAccessor autoAccessor) =>
        // Class member declarations - handled within class processing, not executed directly
        ExecutionResult.Success();

    internal ExecutionResult VisitStaticBlock(Stmt.StaticBlock staticBlock) =>
        // Class member declarations - handled within class processing, not executed directly
        ExecutionResult.Success();

    internal ExecutionResult VisitEnum(Stmt.Enum enumStmt)
    {
        ExecuteEnumDeclaration(enumStmt);
        return ExecutionResult.Success();
    }

    internal ExecutionResult VisitNamespace(Stmt.Namespace ns) => ExecuteNamespace(ns);

    internal ExecutionResult VisitImportAlias(Stmt.ImportAlias importAlias) => ExecuteImportAlias(importAlias);

    internal ExecutionResult VisitReturn(Stmt.Return returnStmt)
    {
        // A bare `return;` completes with `undefined` — distinct from `return null;`. Emitting the
        // undefined sentinel here (rather than C# null, which represents JS null) is what makes a
        // generator's completion value and a plain function's return value `undefined` instead of
        // conflating them with null (#480). `return <expr>` preserves whatever the expression
        // evaluates to, so an explicit `return null;` still yields null.
        if (returnStmt.Value == null)
            return ExecutionResult.Return(RuntimeValue.Undefined);
        var value = EvaluateRV(returnStmt.Value);
        // Host objects can contain a boxed primitive that still needs normalization.
        return value.IsObject ? ExecutionResult.Return(value.ToObject()) : ExecutionResult.Return(value);
    }

    internal ExecutionResult VisitImport(Stmt.Import import) =>
        // Ordinary imports were handled in BindModuleImports. A standalone
        // statement must not silently discard an unsupported source import.
        import.IsSourcePhase
            ? throw ParsedModule.UnsupportedSourceImport(_environment.ModulePath, import.Keyword)
            : ExecutionResult.Success();

    internal ExecutionResult VisitImportRequire(Stmt.ImportRequire importReq) => ExecuteImportRequire(importReq);

    internal ExecutionResult VisitExport(Stmt.Export exportStmt) => ExecuteExport(exportStmt);

    internal ExecutionResult VisitDirective(Stmt.Directive directive) =>
        // Directives are processed at the start of interpretation for their side effects (strict mode)
        // Their string expression still contributes a normal completion value.
        ExecutionResult.Success(RuntimeValue.FromString(directive.Value));

    internal ExecutionResult VisitDeclareModule(Stmt.DeclareModule declareModule) =>
        // Module/global augmentations and ambient declarations are type-only
        // No runtime effect - types were merged during type checking
        ExecutionResult.Success();

    internal ExecutionResult VisitDeclareGlobal(Stmt.DeclareGlobal declareGlobal) =>
        // Module/global augmentations and ambient declarations are type-only
        // No runtime effect - types were merged during type checking
        ExecutionResult.Success();

    internal ExecutionResult VisitUsing(Stmt.Using usingStmt) => ExecuteUsingDeclaration(usingStmt);
}
