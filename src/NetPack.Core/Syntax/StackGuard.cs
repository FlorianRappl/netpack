namespace NetPack.Syntax;

using System;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;

/// <summary>
/// Lets the recursive passes handle a tree of any depth. A tree can get very deep without
/// anything being nested for a reader, for instance in <c>a + b + c + …</c> as written by
/// a code generator, or in a long chain of calls. Running out of stack cannot be caught
/// in .NET, it ends the process.
///
/// Every function at which a recursion closes has to check <see cref="IsLow"/> and move
/// on by means of <see cref="Continue{T}(Func{T})"/> if so. The lambda for that belongs in
/// a function of its own, as otherwise each call allocates its closure. With a static lambda
/// that gets the arguments, as in <see cref="Continue{T, TResult}"/>, there is none.
/// </summary>
internal static class StackGuard
{
    // Only reserved. The system provides the memory once it is used.
    private const int StackSize = 64 * 1024 * 1024;

    /// <summary>True if what is left of the stack should not be used for a recursion.</summary>
    public static bool IsLow => !RuntimeHelpers.TryEnsureSufficientExecutionStack();

    /// <summary>Runs the function with a new stack and waits for the result.</summary>
    public static T Continue<T>(Func<T> function)
    {
        var result = default(T)!;
        Continue(() => { result = function(); });
        return result;
    }

    /// <inheritdoc cref="Continue{T}(Func{T})"/>
    public static TResult Continue<T, TResult>(Func<T, TResult> function, T argument) => Continue(() => function(argument));

    /// <inheritdoc cref="Continue{T}(Func{T})"/>
    public static void Continue<T>(Action<T> action, T argument) => Continue(() => action(argument));

    /// <inheritdoc cref="Continue{T}(Func{T})"/>
    public static void Continue(Action action)
    {
        ExceptionDispatchInfo? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception exception)
            {
                error = ExceptionDispatchInfo.Capture(exception);
            }
        }, StackSize);

        thread.Start();
        thread.Join();
        error?.Throw();
    }
}
