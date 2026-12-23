using System.Diagnostics;
using System.Text.RegularExpressions;
using DotNetBoostSample.Application.Abstractions.Cqrs;
using DotNetBoostSample.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DotNetBoostSample.Tests.Integration;

/// <summary>
/// Fails a query that writes. <see cref="IQuery{TResponse}"/> promises to change nothing; in every host
/// the suite boots, a write EF Core sends while a query is being answered — by its handler, or by
/// anything it calls — throws, and so fails the test that asked.
/// </summary>
internal sealed partial class QueriesOnlyRead<TRequest, TResponse> : IPipelineBehavior<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    /// <inheritdoc/>
    public async Task<TResponse> HandleAsync(TRequest request, Func<Task<TResponse>> next, CancellationToken ct)
    {
        // Ends with this method: what an async method sets, its caller never sees.
        if (request is IQuery<TResponse>) WriteWatch.Query.Value = typeof(TRequest).FullName;

        return await next();
    }
}

/// <summary>Hears every command EF Core is about to send, whichever context it comes from.</summary>
internal sealed partial class WriteWatch : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>
{
    private static readonly Lazy<IDisposable> Subscription = new(() => DiagnosticListener.AllListeners.Subscribe(new WriteWatch()));

    /// <summary>The query being answered, if one is.</summary>
    public static readonly AsyncLocal<string?> Query = new();

    /// <summary>Called before a host boots: EF Core stops asking for a while once it has found nobody listening.</summary>
    public static void Start() => _ = Subscription.Value;

    public void OnNext(DiagnosticListener listener)
    {
        if (listener.Name == DbLoggerCategory.Name)
            listener.Subscribe(this, name => name == RelationalEventId.CommandExecuting.Name);
    }

    public void OnNext(KeyValuePair<string, object?> message)
    {
        if (Query.Value is { } query && message.Value is CommandEventData { Command.CommandText: var sql } && Writes().IsMatch(sql))
            throw new InvalidOperationException(
                $"{query} is a query and writes to the database. Make it a command, or write before it is sent.\n{sql}");
    }

    public void OnCompleted() { }

    public void OnError(Exception error) { }

    [GeneratedRegex(@"^\s*(INSERT|UPDATE|DELETE|MERGE|TRUNCATE|CREATE|ALTER|DROP)\b", RegexOptions.Multiline)]
    private static partial Regex Writes();
}

/// <summary>That <see cref="QueriesOnlyRead{TRequest,TResponse}"/> is in place, and tells a write from a read.</summary>
[Collection(SampleAppCollection.Name)]
public sealed class QueriesOnlyReadTests(SampleApp app)
{
    private sealed record Reads : IQuery<int>;

    private sealed record Writes : ICommand<int>;

    [RequiresDockerFact]
    public Task A_query_that_writes_fails_and_a_command_does_not() => app.WithScopeAsync(async services =>
    {
        var products = services.GetRequiredService<AppDbContext>().Products;

        Task<int> DeleteNoneAsync() => products.Where(p => p.Id == -1).ExecuteDeleteAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => AskAsync(new Reads(), DeleteNoneAsync));
        Assert.Equal(0, await AskAsync(new Reads(), () => products.CountAsync(p => p.Id == -1)));
        Assert.Equal(0, await AskAsync(new Writes(), DeleteNoneAsync));

        Task<int> AskAsync<TRequest>(TRequest request, Func<Task<int>> handle) where TRequest : IRequest<int> =>
            services.GetServices<IPipelineBehavior<TRequest, int>>()
                .OfType<QueriesOnlyRead<TRequest, int>>().Single()
                .HandleAsync(request, handle, CancellationToken.None);
    });
}
