# Data versioning design

## What it is

A **data version** is the short opaque label a query result carries so that a client asking for it again can be told "nothing has changed" instead of being sent the whole answer. On the wire it is an HTTP entity-tag: the response carries `ETag`, the client sends it back as `If-None-Match`, and a matching request is answered `304 Not Modified` with no body.

One value type carries it end to end: `DataVersion` in `src/ServiceControl.Persistence/Infrastructure/DataVersion.cs`. Every persister produces one, `QueryStatsInfo.Version` carries it out of the persistence layer, and the Web API turns it into the header. It is a `readonly struct`, so `default` is a legitimate value and no variable of the type can be null.

This is the primary (error) instance only. The audit instance still carries a `string ETag` on its own `QueryStatsInfo` and has not been converted.

## The one rule

**If a field the response renders can change without the version changing, a client caches that page forever and nothing reveals it.** No log line, no exception, no failing test.

The rule covers fields that can change on their own. A field that is a **pure function of a covered field** cannot: it moves only when its source does, and the source already moves the version, so the page is never stale on the field's own account. `CustomCheckView.Internal` is that case. It is a computed, get-only property classified out of `CustomCheckId` at read time (see `InternalCustomCheckClassification`), which is itself a version term. The view, not the stored `CustomCheck`, is what `/api/customchecks` renders. Being get-only, it cannot be assigned at all, so the reflection test above never sees it as a field that could drift. The one residual window is a ServiceControl upgrade that reclassifies while a client holds a pre-upgrade tag, and it closes itself: internal checks re-report every 5s to 1h, which moves `ReportedAt` and therefore the version.

The promise is scoped to **one URL**, because a client only ever sends a validator back to the URL that issued it. So what must never happen is one URL answering `304` when its own body would have differed. Two different URLs sharing a value is harmless: an HTTP cache is keyed on the whole URL.

That scoping is what makes a backend's own token usable. RavenDB's result etag stands for the state of the index behind the query, so it moves on any write the query could see, but it says nothing about which page was asked for: every `/api/errors` URL shares one value, whatever the page, sort or filter. The EF Core persisters compose over the rows they returned, so theirs differ per page. Both satisfy the rule.

## Making one

| Factory                                 | Use it for                                                                                      |
| --------------------------------------- | ----------------------------------------------------------------------------------------------- |
| `FromToken(string)` / `FromToken(long)` | a token the backend already produces, such as a RavenDB index etag or document change vector    |
| `Compose(terms)`                        | named terms over aggregates, where an aggregate provably moves with the fields it stands in for |
| `OverRows(summary, rows, fields)`       | a list the response renders row by row: summary terms for the whole set, plus one term per row  |
| `OverRows(summary, rows)`               | the same, for rows that declare their own fields by implementing `IVersionedRow`                |
| `Combine(instances)`                    | one version for a result gathered from several instances                                        |
| `FromClient(header)`                    | a validator a caller sent back, in any shape an old or current instance might emit              |

`Compose` digests its terms and emits the result as a GUID, so the tag reveals nothing about the values behind it. The terms go into the hash one at a time rather than being joined into a string first, so the largest thing ever held in memory is a single row rather than the whole page.

Every term's value, and every field inside a row, is **length prefixed**. Without that, free user text carrying a delimiter could make two different results digest identically: a failure group titled `x.y` with an empty `Type` would collide with one titled `x` whose `Type` is `y`. Term names are not prefixed, because they are literals in the code rather than anything a user can type. `Format` accepts strings, `bool`, `DateTime` and `DateTimeOffset` (both by ticks) and anything `IFormattable` under the invariant culture, and **throws** on anything else, because a type whose `ToString` is not a documented function of its content would pin the version silently.

`OverRows` names rows by position, so a caller whose query has no `ORDER BY` has to sort them first or the validator churns.

`GET /api/migration` is the `OverRows` case for a response that is partly in-process state. Its summary terms are the phase, the cancel request and host opened stamps, the copier snapshot (`run_state`, `current_category_id`, `started_at`, `stopped_at`, `has_error`, and `last_error` when the caller may read it), whether the caller sees error text, the running category's `rows_per_second`, and the category count. Each category contributes `(category_id, version, stored_state, earliest, accepts_no_lower_bound)`, the last two from its `copy_range`, after the categories are sorted by kind, order and id. The stored state is a term because a category with no row and the row its start writes can share a `Version`. Every rendered row field changes only through a save that increments `Version`, and the other derived fields (operator state, whether the category is copyable, the counts, the available actions and the rest of `copy_range`) are pure functions of those terms, the `CustomCheckView.Internal` case above. The two copy range terms move without `Version`: `earliest` follows the clock, as the start of the UTC day one retention period ago, so it moves the tag at most once per UTC day and only while the date can change, and whether no lower bound is accepted follows the settings. The rate is a term because it follows the clock and the copier's memory. The projection rounds it to one decimal, so a poll between batches keeps the tag unless the rate moved. The error visibility term exists because the same URL renders differently for a reader and a manager, and the two must never share a tag. `phase: none` still produces a real version.

The audit instance's EF Core persisters give each row only its `CreatedOn` and `Id` as fields. That covers everything the row shows only because audit rows are inserted and deleted, never updated. A change that updates an audit row in place has to version over the fields the response renders instead.

## Absence

`DataVersion.None` is `default`, and it means there is no version to offer. Two parties that both know nothing have not established that nothing changed, so **absence must never answer `304`**: an empty validator that matched itself would serve a cached page for every request forever.

`None` means "no answer", not "no rows". A query that found nothing still produces a real version, because a list always contributes a summary term and `Compose` over `[("messages", 0)]` is as good a validator as any other. So an empty page is cacheable, and a client watching something that stays empty gets its `304`. What produces `None` is a question that was never answered: a store that has no token of its own to offer, a remote instance that timed out or refused the call, a response whose `ETag` header was absent or unparseable.

`Combine` returns `None` as soon as any instance reports none, and that is why: an instance reporting none is one whose data could not be seen at all, so no promise can be made about it. It is not an instance reporting that it is empty, which would come with a version like anything else.

## Reaching the client

`WithEtag` emits **every** tag weak, as `W/"…"`. Nothing here can promise the response bytes: response compression rewrites them without touching the tag, and no endpoint enables range processing, which is the one thing an exact validator would buy. RFC 9110 requires `If-None-Match` to use the weak comparison anyway, so the marking costs nothing.

`NotModifiedStatusHttpHandler` turns a matching request into a `304`. It compares with `EntityTagHeaderValue.Compare(useStrongComparison: false)`, because `Equals` on that type compares strength as well as the tag and its own documentation says not to use it for this. `*` matches whenever a representation exists.

## Across instances

Scatter-gather endpoints merge one version per instance through `Combine`. It is keyed on instance id and sorted ordinally, so the composite is independent of the order instances answered in but still moves if two instances swap which validator they report.

An API whose own instance holds none of the data drops its own result before aggregating, via `AggregateStatsFromRemotesOnly`. That instance is not a source for the query and never ran one, so its placeholder is a non-participant rather than an instance that went quiet. Left in, it would take the composite to `None` on every request, and the endpoint would never emit a tag at all.
