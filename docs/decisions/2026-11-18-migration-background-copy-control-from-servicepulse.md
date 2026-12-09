# The background copy of the RavenDB to SQL migration is controlled from ServicePulse

- Date: 2026-11-18
- Status: Proposed
- Implementation: ServiceControl [#6242](https://github.com/Particular/ServiceControl/pull/6242), [#6244](https://github.com/Particular/ServiceControl/pull/6244), [#6245](https://github.com/Particular/ServiceControl/pull/6245) and [#6247](https://github.com/Particular/ServiceControl/pull/6247), and ServicePulse [#3220](https://github.com/Particular/ServicePulse/pull/3220).
- Builds on: [Migration overview](../migration/ravendb-to-sql-migration-overview.md), [Migration instructions](../migration/ravendb-to-sql-migration-instructions.md).

## Context

The migration from RavenDB to SQL Server or PostgreSQL copies in two phases. The required categories copy while ServiceControl is stopped, and that is the outage. The optional categories copy in the background after ServiceControl opens on SQL. They are the unresolved failed messages, the group comments, the event log, and the archived and resolved failed messages with their bodies. On a large instance the background copy runs for hours or days, and it reads every body from RavenDB one round trip at a time.

The migration engine copies an optional category only once the category has a checkpoint row, and the row's state decides whether it copies. The background copy runs while ServiceControl is open on SQL, and the migration's command-line options need ServiceControl stopped. An operator who wants to see how far the copy has got, or to start, pause, resume, retry or abandon a category, has to do it from ServicePulse.

Operators also want to copy less history than retention keeps, for example only the last six months of the archive. The checkpoint table stores a windowed category's range as `StartedAt` and `StartedWindowSeconds`, and the engine copies from `StartedAt` less the window, but nothing set the window.

Constraints that shaped the decision:

- Stopping the engine mid-batch is safe. Rows and checkpoint commit in one transaction, so a stopped category stays at its committed cursor and the next run resumes it. A stop costs at most one batch of rework.
- The background copier writes the optional checkpoint rows while it runs. A second writer on the same row fails on the row's `Version`. Any other write path must either stop the copier first or accept a conflict with it.
- RavenDB keeps expiring documents while a category does not copy, so a long pause loses the oldest rows of the range. A windowed category walks from the newest row to the oldest with a date cursor, so an expired cursor row does not stop it.
- An embedded RavenDB source is a server process. Each run of the copier creates and disposes its own source, so stopping a run includes a server shutdown, and the next run includes a start.
- The event log cannot be read twice. SQL renumbers event log items, and once ServiceControl has opened, copied rows cannot be told from events written since. A Failed event log can only be abandoned.
- Most primaries run RavenDB, and ServicePulse polls the Dashboard on every primary. ServicePulse would have to special-case a route that answers an error on RavenDB.
- Abandon and cancel are final, and `last_error` can carry the RavenDB URL and the data directory. Role-based access decides who acts and who reads error text.
- ServiceControl and ServicePulse are separate repositories with separate release trains. ServicePulse must build against a frozen contract before ServiceControl ships, and the page stays hidden until the migration is released.

## Decision

The main instance serves the status and the actions:

| Route | Permission |
| --- | --- |
| `GET /api/migration` | `error:migration:view`, in the Read set |
| `POST /api/migration/categories/{categoryId}/start`, `/pause`, `/resume`, `/retry`, `/abandon` | `error:migration:manage`, in the Configure set |
| `POST /api/migration/cancel` | `error:migration:manage` |
| `PUT /api/migration/categories/{categoryId}/copies-from` | `error:migration:manage` |

`GET` answers 200 with `phase: none` on a RavenDB primary and on a SQL primary with no checkpoint row, so the Dashboard poll needs no special case. An action answers 501 on RavenDB, and 409 when the state does not allow it, as the retention purge does. ServicePulse shows a Dashboard banner, a Data migration page and a nav item on this API.

Every action holds `MigrationCopierCoordinator.Exclusive`, a gate that the copier also takes for its decisions at the start and the end of a run. Under the gate, an action that writes a row first stops the running copy and waits up to 30 seconds for its engine to stop. It then asks the rules again on what the stopped run left, writes, and wakes the copier. When the copy does not stop in time, the action is refused and nothing is written. So the copier and an action never write at the same time, and the `Version` check is left to catch a second ServiceControl on the same database.

The actions on one optional category:

- Start writes the category's row: `NotStarted`, with `StartedAt` set to now. For a windowed category it also writes `StartedWindowSeconds` as `StartedAt` less the chosen date, so the existing window column holds the date. The default date is the start of the UTC day one retention period ago. The API refuses an earlier date, because SQL's retention would delete those rows soon after they are copied. It also refuses a date after the host first opened on SQL, because RavenDB holds no newer rows. A category without a window takes no date.
- Pause saves the row as `Paused`. The copier skips a Paused row, so the pause survives a restart and the other categories carry on.
- Resume saves a Paused row as `InProgress`. It also wakes a copier that stopped on an error while the category was still copying, so an operator recovers from a RavenDB outage without a restart.
- Retry resets a Failed row through `MigrationOperatorCommands.ApplyRetry`, and the next run reads the category again from the start. The event log refuses it.
- Abandon saves the row as `Abandoned` through `MigrationOperatorCommands.ApplyAbandon`. That command also abandons every unfinished category that needs the named category's data, but no optional category has such a dependant, so an abandon from ServicePulse abandons only the named category. What the category copied stays in SQL.

Cancel covers the whole background copy. The API writes the request first, as the `Migration/BackgroundCopyCancelRequested` settings row, and then stops the running copy without waiting for it. Once its engine has stopped, the copier abandons every optional category that is not finished, in registry order. That includes a Failed category and one never started, which gets an Abandoned row of its own. The copier then clears the request and raises `MigrationCancelled`. A crash between the request and the last row leaves the request in place, and the next start finishes the abandon. A second cancel is accepted only while the request is pending and the copier stopped on an error, which retries an abandon that failed. Cancel keeps the instance on SQL.

One function, `MigrationCheckpointRules.Phase`, decides the phase for `GET` and every action from the rows, the cancel request and the copyable categories, never from the in-process run state. `MigrationCheckpointRules.CategoryActions` and `MigrationCheckpointRules.AvailableActions` decide which actions each category and the whole copy accept, and the status serves them as `available_actions`, so ServicePulse renders only the buttons the instance accepts. The in-process run state counts only when the copier stopped on an error, to offer resume or a repeated cancel. That is safe because only the main instance copies and serves these routes.

A date change moves a started windowed category's copies-from date. It rewrites the window back from the stored `StartedAt` through `MigrationOperatorCommands.MoveCopiesFromRow`, and nothing is read again:

- A later date stops the walk sooner and keeps what it copied.
- An earlier date continues the walk from its cursor and reopens a Done category.
- A Failed category keeps its state, and the date applies after a retry.

A date cannot change once the whole background copy is Finished or being cancelled. It also cannot change on a category that has not started, because the start takes the date, on an Abandoned category, or on a Failed event log. The status gives each windowed category a `copy_range`: the date, how far back the walk has got, whether the date can change and why not, and the earliest and latest dates a change accepts.

A reader sees `has_error`, and only a caller with `error:migration:manage` sees `last_error`. Each action raises an event into the activity feed after it has taken effect: `MigrationCategoryStarted`, `MigrationCategoryPaused`, `MigrationCategoryResumed`, `MigrationCategoryRetried`, `MigrationCategoryAbandoned`, `MigrationCancelled` or `MigrationCopiesFromChanged`. Each action also writes an audit log entry, with `success` false on a refusal.

## Consequences

- Every action that writes a row stops the running copy, so it reworks at most one batch, and on an embedded source it shuts the RavenDB server down and starts it again. Accepted: actions are rare, and the alternative is an action that races the copier on the row's `Version`.
- RavenDB keeps expiring rows while a category is paused, so a long pause loses the oldest rows of its range. Mitigation: the pause event text, the ServicePulse page and the instructions say so, and the instructions say not to pause for longer than needed.
- SQL retention deletes nothing while a category's row is unfinished, so a started category that is paused or Failed holds retention back and the SQL database grows. Mitigation: the retention custom check fails while retention is held back, and the instructions say to resume, retry or abandon the category, or to cancel the background copy.
- Cancel abandons a Failed category and a never-started one along with everything else, so a category that a retry could have saved is given up. Mitigation: ServicePulse confirms cancel with explicit wording, and per-category retry and abandon remain for an operator who wants to be selective.
- A later date leaves the rows already copied from before it in SQL, and in the counts. Mitigation: the ServicePulse dialog, the event text and the instructions say so.
- The `ETag` of `GET /api/migration` includes the copier's in-process snapshot, so the tag moves when the copier changes category even though no row changed. Accepted: the page shows the current category, so a stale tag would hide it. The tag also includes whether the caller sees error text, so a reader and a manager never share a tag for the same URL.
- The `ETag` of a windowed category moves at UTC midnight while its date can change, because the earliest date a change accepts follows the clock. Accepted: one extra full response a day per poller. A finished copy serves no earliest date, so its tag holds.
- A percentage and a time left per category need `source_total`. The source estimates it from its indexes, without reading documents, when a category first runs. A date change clears it only when the row will read again, and the next run estimates the new range. Accepted: the field is absent for a category the source cannot count cheaply, and ServicePulse then shows no percentage.
- The gate couples HTTP requests to the copier, and the wrong order would hold every action for up to 30 seconds. Mitigation: the copier signals that its engine stopped and ends the run before it takes the gate at the end of a run, it does no RavenDB I/O under the gate, and the coordinator and copy run tests hold the gate.
- A windowed walk refuses a missing, changed or incomplete RavenDB index, and one still catching up after 30 minutes, and the category stays copying with `last_error` naming the index. Accepted: a partial index would leave rows out without a trace, and the read-only source cannot deploy one. Resume waits for a catching-up index again. A missing or changed index cannot be fixed once ServiceControl has opened on SQL, because running ServiceControl on RavenDB again could lose messages, so the exits are abandon and cancel. The instructions tell the operator to start the new version on RavenDB once before the migration; nothing checks it.
- A stop for an action can orphan message bodies, because body-carrying writers write bodies before the transaction. Accepted under the existing open decision on orphan bodies.
- Only administrators can act. With authentication off, every caller is an administrator and the audit log carries the anonymous user, as it does for the retention purge. Accepted: the audit log still records each action and its outcome.
- `MigrationApi` resolves `IMigrationCheckpointStore`, `IMigrationTarget` and `IMigrationTargetReadiness` through `IServiceProvider.GetService`, because the RavenDB persister registers none of them. This follows `OptionalCategoryCopier` and `MigrationBeforeTheHostOpens`, and it is not a documented exception to the explicit container registration guideline. Accepted and named in the pull request.
- Nothing checks that the build that resumes a paused category is the build that last ran against RavenDB. Mitigation: the instructions say to finish or cancel the background copy before an upgrade. Recording the ServiceControl version on the checkpoint row is open with the engine owner.
- Ingestion-only workers and SQL imports are unaffected, because they neither serve the API nor copy, and they do not read the cancel request.
- The feature ships dark. `MigrationIsReleasedCheck` refuses every copy in Release builds, so the page stays hidden until the pull request that removes the check. That pull request must also bump the embedded ServicePulse to a release that contains the page.
- Two repositories share one contract. Mitigation: the ServiceControl pull request approves JSON fixtures rendered through the real serializer. There is one for every phase, one for a copier stopped on an error, one for the action outcomes and one for the date change outcomes, and the error cases also have a version as a reader sees them. ServicePulse copies them verbatim as its test preconditions.

## Alternative approaches

- Keep steering as a command-line concern with the host stopped. It needs no API, no permissions and no second repository. It is rejected because every decision becomes an outage of the main instance, and an operator cannot see the background copy from ServicePulse at all.
- Start every optional category when ServiceControl opens, with dates from configuration. It needs no start route. It is rejected because an operator could not choose per category whether to copy it, or from which date, without editing configuration and restarting the main instance, and ServicePulse cannot read or change a setting.
- Pause the whole background copy with one durable marker. An earlier draft of this change did that. It is rejected because the engine already skips a Paused row, so a second pause mechanism would duplicate it, and an operator could not keep the unresolved failed messages copying while the archive waits.
- Write the Paused or Abandoned row while the copier runs, and let its next save conflict. It needs no gate. It is rejected because the action and the copier then race on the row's `Version`, so the action fails at random under load, and the copier cannot tell the conflict from a second ServiceControl on the same database.
- No whole-copy cancel, only per-category abandon. It is the smallest API. It is rejected because giving up the copy then takes one request per category, and a crash or a client disconnect between them leaves a partly abandoned copy with no record of intent. Cancel writes its request first, so it survives a crash halfway.
- Abandon inside the cancel request, answering only after the rows are written. It is simpler to reason about from the client. It is rejected because the request token can cut the work when the client disconnects, a crash between the stop and the last row would leave no record of intent, and a synchronous wait would be consumed by the embedded server shutdown.
- Wait for the whole run task when stopping the copy, instead of for a signal that the engine stopped, raised before the source is disposed. It is rejected because the run task includes the embedded RavenDB shutdown, which has a 30 second budget of its own, so every action would wait on it.
- Answer 501 on RavenDB for `GET`, as the retention status does. It is consistent with the other migration routes. It is rejected because the Dashboard polls the route on every primary and most primaries run RavenDB, so ServicePulse would have to treat an error as the normal case.
- Show `last_error` to every role. It is the simplest contract. It is rejected because the error text can carry the RavenDB URL and the data directory, which the Read set must not see.
- A migration custom check for status, which ServicePulse already renders. It is rejected because custom checks are being removed from ServiceControl.
- Store the date in a `CopiesFrom` column. An earlier draft of this change added one. It is rejected because the checkpoint table already stores `StartedWindowSeconds` and the engine reads the date from it, so a second column would record the same date twice, could disagree with it, and would change the engine's schema.
- Re-read the date between batches, so a change applies without a stop. It is rejected because the API's write would then fail the engine's next commit on the row's `Version`, and a stream's lower bound is fixed when its query starts.
- Store a date change as a durable request that the copier applies at its next run, as cancel works. It is rejected because the response could not show the applied date, the status would need a pending field, and a request that lands after the copier finished is lost or reopens a finished copy. Cancel needs that form because it writes several rows and must survive a crash halfway, and a date change is one row.
- Re-read a category from its start when its date moves earlier. It is rejected because the event log cannot be read twice, and re-reading the archive repeats every body read.
- Save a date without stopping the run when the row is not the one the run copies. It saves one batch of rework and a server start. It is rejected because it depends on which rows a run writes, and the reopened category would wait behind the running one.
- Stream the collection filtered by date when the index is incomplete. It is rejected because a collection streams in id order, not date order, so it can neither walk newest first nor resume from a date cursor.
