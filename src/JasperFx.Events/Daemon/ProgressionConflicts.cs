namespace JasperFx.Events.Daemon;

/// <summary>
/// jasperfx#1501: decides whether a failure that reached a shard means another runner owns that shard's progression,
/// the same verdict as a <see cref="ProgressionProgressOutOfOrderException" />. <see cref="ShardFailure.For(Exception, DateTimeOffset, bool)" />
/// classifies such a failure as <see cref="ShardFailureCategory.ProgressionOutOfOrder" />, and the daemon stops the
/// shard rather than pausing it.
///
/// <para>
/// A store reports a progression conflict as a <see cref="ProgressionProgressOutOfOrderException" /> wherever it can
/// tell: an update that found the row no longer at the batch's floor. One case it may not be able to translate: two
/// copies of a shard starting together from no progression row both insert one, and the loser's insert fails on the
/// row's key with the driver's own unique-violation exception (Marten's <c>insert into mt_event_progression</c> fails
/// with SQLSTATE 23505). Nothing in that exception says "progression" to the daemon, so it used to be classified as
/// <see cref="ShardFailureCategory.Other" /> and paused the shard, which recovery written for
/// <see cref="ShardFailureCategory.ProgressionOutOfOrder" /> never matched.
/// </para>
///
/// <para>
/// A store adds a classifier with <see cref="AddClassifier" /> that recognizes a unique violation on its own
/// progression table, and only that: a unique violation on a projected document's table is a fault of the projection
/// and must stay <see cref="ShardFailureCategory.Other" />. The whole exception graph is walked -- inner exceptions
/// and <see cref="AggregateException.InnerExceptions" /> -- because the driver's exception routinely arrives wrapped
/// in a store's command exception.
/// </para>
/// </summary>
public static class ProgressionConflicts
{
    private static Func<Exception, bool?>[] _classifiers = [];
    private static readonly object _locker = new();

    /// <summary>
    /// Add a classifier for one store or driver. Return true for an exception that means another runner wrote this
    /// shard's progression row first, such as a duplicate key on the progression table's first insert, false to
    /// say an exception is not one, and null for anything the classifier does not recognize. Adding the same
    /// delegate twice adds it once.
    /// </summary>
    public static void AddClassifier(Func<Exception, bool?> classifier)
    {
        ArgumentNullException.ThrowIfNull(classifier);

        lock (_locker)
        {
            if (_classifiers.Contains(classifier)) return;
            _classifiers = [.._classifiers, classifier];
        }
    }

    /// <summary>
    /// Whether anything in <paramref name="exception" />'s graph is a <see cref="ProgressionProgressOutOfOrderException" />,
    /// or an exception a classifier added with <see cref="AddClassifier" /> calls a progression conflict.
    /// </summary>
    public static bool IsProgressionConflict(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return isConflict(exception, 0);
    }

    // Exception graphs can in principle be cyclic or absurdly deep; nothing real is 32 levels deep
    private const int MaxDepth = 32;

    private static bool isConflict(Exception exception, int depth)
    {
        if (depth > MaxDepth) return false;

        if (classify(exception)) return true;

        if (exception is AggregateException aggregate)
        {
            return aggregate.InnerExceptions.Any(x => isConflict(x, depth + 1));
        }

        return exception.InnerException != null && isConflict(exception.InnerException, depth + 1);
    }

    private static bool classify(Exception exception)
    {
        if (exception is ProgressionProgressOutOfOrderException) return true;

        foreach (var classifier in _classifiers)
        {
            if (classifier(exception) is { } verdict) return verdict;
        }

        return false;
    }
}
