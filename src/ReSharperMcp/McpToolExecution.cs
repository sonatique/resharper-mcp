using System;
using System.Threading.Tasks;
using JetBrains.Application;
using JetBrains.Application.Threading;
using JetBrains.Lifetimes;
using JetBrains.ProjectModel;
using JetBrains.ReSharper.Psi;

namespace ReSharperMcp
{
  /// <summary>
  ///   Runs interruptible PSI reads and optional main-thread continuations against committed documents.
  /// </summary>
  public sealed class McpToolExecution
  {
    /// <summary>The longest a tool may wait for the IDE, on top of the usual call limit.</summary>
    public const int MaxWaitSeconds = 600;

    private readonly Lifetime _lifetime;
    private readonly IShellLocks _locks;
    private readonly IReadConstraint _committed;
    private readonly Func<IDisposable> _changing;

    public McpToolExecution(Lifetime lifetime, IShellLocks locks, ISolution solution, Action<string> progress,
      Func<IDisposable> changing)
    {
      _lifetime = lifetime;
      _locks = locks;
      _changing = changing;
      Progress = progress ?? (_ => { });
      // Not `new AllDocumentsAreCommittedReadConstraint(...)`: that class is internal from Rider 2026.3 on.
      _committed = solution.GetPsiServices().Files.AllDocumentsAreCommittedConstraint;
    }

    /// <summary>
    ///   Sends a progress message to a caller that asked for them; otherwise does nothing. Throws
    ///   <see cref="OperationCanceledException" /> once that caller has gone.
    /// </summary>
    public Action<string> Progress { get; }

    /// <summary>
    ///   Wraps a change made on the main thread. In Visual Studio, the documents it changes are saved after the call.
    /// </summary>
    public IDisposable Changing() => _changing();

    /// <remarks>
    ///   The callback may be retried when IDE writes interrupt it; it must have no side effects.
    /// </remarks>
    public Task<T> Read<T>(Func<T> read) =>
      _locks.StartConstrainedReadActionAsync(_lifetime, _committed, () =>
      {
        var result = read();
        Interruption.Current.CheckAndThrow();

        return result;
      });

    /// <remarks>
    ///   Prepare may be retried. The SDK reruns it if another write invalidates its main-thread continuation.
    ///   Only the continuation may modify the model.
    /// </remarks>
    public Task<T> ReadThenMain<T>(Func<ReadAndWriteScope, ReadAndWriteScope.ReadResult<T>> prepare) =>
      _locks.StartConstrainedReadAndMainThreadActionAsync(_lifetime, _committed, scope =>
      {
        var result = prepare(scope);
        Interruption.Current.CheckAndThrow();

        return result;
      });
  }
}
