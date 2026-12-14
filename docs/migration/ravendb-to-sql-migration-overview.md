# Migration Engine: Design Overview

> [!NOTE]
> This build does not carry the whole migration yet. This page describes it as it will be when it ships. `MigrationIsReleasedCheck` refuses production copies until it does.

[The instructions](ravendb-to-sql-migration-instructions.md) describe how an operator runs the migration, and the [system diagram](migration-system-design-diagram.svg) shows which class does what.

## Overview

### What this is

- The migration moves an **error instance's** data from RavenDB to SQL Server or PostgreSQL, so a customer can switch persisters and keep their data.
- The ServiceControl executable provides an interactive offline command and an online background copier. There is no separate tool.
- **The audit instance is out of scope.** There is no migration path for the audit instance.
- **The monitoring instance is out of scope.** It keeps its data in memory, so there is nothing to move.

### TL;DR

- **Retention does most of the work.** Error retention is 5 to 45 days and event retention defaults to 14 days, so most of RavenDB ages out on its own within weeks.
- **What the instance needs to open is copied while it is closed.** This is the *required* data. Most of it is small.
- **Everything else is copied in the background while it runs.** This is the *optional* data: the unresolved failed messages, the group comments, the event log and the archived and resolved messages. ServiceControl starts each one by itself when it opens, and each carries on after a restart. In ServicePulse you can pause, retry or abandon a category, and move how far back a windowed one copies.
- **Anything not copied ages out of RavenDB**, and the customer deletes the old database when ready.
- **The failed messages copied during the outage are the recent errors, every retry-issued message and every message that holds a retry claim.** The recent errors are the failed messages RavenDB last modified at or after one hour before the newest unresolved message's last-modified time, in any status. There is no upper bound, see [Recent errors](#recent-errors). With no unresolved message there are none. A retry-issued message copies whatever its age, whether or not its retry claim remains, and so does any other message that still holds a claim. Older unresolved messages that hold no claim copy in the background, so a big unresolved backlog does not lengthen the outage. Every message in the recent set lengthens the outage, including messages changed after the newest unresolved message's last-modified time. `--start-data-migration` counts the required rows before it copies.
- **A big archive does not make the outage longer, as long as RavenDB has indexed every failed message.** The copy finds the retry-issued and recent messages through a RavenDB index, and waits for it to catch up first. If the index is broken or incomplete, the copy reads every failed message instead and logs a warning. Then a big archive does make the outage longer.

```mermaid
flowchart LR
    A["--start-data-migration: checks"] --> B["Copy required data<br/>ServiceControl stopped"]
    B --> V["Required all Done<br/>or Abandoned"] --> P["Command exits:<br/>start ServiceControl"]
    P --> C["ServiceControl opens<br/>every optional category starts<br/>and copies in the background"]
    C --> D["Everything Done or<br/>Abandoned: no further copying"]
```

### When something goes wrong, you decide what happens next

The end goal is simple: **either all the data comes across, or you explicitly give up on a named part of it.**

- **Each *category* of data is in one of five states:** Copying, Done, Failed, Abandoned, or Paused, which only an optional category can be.
- **The copier copies one optional category at a time.** `GET /api/migration` reports `copying` for the category the copier is on and `waiting` for every other optional category that is not finished, and for all of them while the copier is not running. A waiting category accepts the same actions as a copying one. The page counts them apart as `optional.copying` and `optional.waiting`.
- **A category that must follow another waits until the other is Done or Abandoned.** The copier stores it as Blocked, which is not an error: the category reports `waiting` with `has_error` false and no `last_error`, and the copier tries it again on its next pass.
- **A category goes Failed when something went wrong**, for example a row it could not copy. It stays Failed. `--migration-status` shows its skip count and any error that stopped it, and the copy lists the rows it skipped as faults, by id and reason, when it ends.
- **For a required category, `--start-data-migration` asks you what to do**, with ServiceControl stopped:
  - Retry, after fixing the cause: the run copies the category again.
  - Abandon: give up on what it has not copied, and keep what it has.
  - Stop: the next run asks again.
- **Every optional category this build can copy starts by itself when ServiceControl opens.** After that, it is paused, resumed, retried or abandoned in ServicePulse, with ServiceControl running. Pausing stops the copy for now, and resuming carries on from where it stopped. Abandoning gives up the rest of the category for good. Either stops the copy within one batch, and the other categories carry on.
- **Cancel in ServicePulse abandons every optional category that is not finished, in one step.** It is final, and ServiceControl stays on SQL.
- **A restart never decides anything for you.** A Failed category stays Failed until you retry or abandon it, so a restart policy cannot loop or lose data.
- **ServiceControl opens once every required category is Done or Abandoned**, and the migration is finished once every category is. An administrator acknowledges a finished migration in ServicePulse, which then hides the Data migration page, its nav item and the Dashboard banner. Retention does not wait for the acknowledgement.

```mermaid
stateDiagram-v2
    [*] --> Copying
    Copying --> Done
    Copying --> Failed: something went wrong
    Failed --> Copying: retry
    Failed --> Abandoned: abandon
    Copying --> Abandoned: abandon before the copy
    Copying --> Paused: pause
    Paused --> Copying: resume
    Paused --> Abandoned: abandon
    Done --> Copying: earlier copies-from date
    Done --> [*]
    Abandoned --> [*]
```

### Goals

- **Short outage.** Only the required data copies while ServiceControl is closed.
- **Support every RavenDB hosting shape.** Embedded, self-hosted or RavenDB Cloud, on one code path.
- **Never write to RavenDB.** RavenDB's own expiration still deletes old failed messages and event log items.
- **No duplicates and no gaps.** The copied rows and the *checkpoint* commit together, so a crash needs no clean-up.
- **Every identifier anything points at is kept.** Only the event log, historic retry operations and pending integration events get new ids, because nothing points at theirs.
- **Refuses rather than half-migrates.** Every check runs before the first row moves.
- **No silent loss.** Every skipped row is counted with a reason, and a migration cannot finish with a category unfinished unless someone deliberately *abandons* it.
- **Gentle on a live instance.** The copy is streamed, so memory does not grow with the database, and a background category can be paused in ServicePulse.
- **Known before it starts, visible while it runs.** `--start-data-migration` counts what the outage has to copy before it asks to start, and progress shows up as it happens.

### Non-goals

- **Zero downtime.** There is a real, if short, outage.
- **Rollback once ServiceControl opens.** Nothing copies SQL rows back to RavenDB.

### The moving parts

```mermaid
flowchart LR
    subgraph host["One ServiceControl process"]
        src["RavenDB<br/>source"] --> eng["Migration<br/>engine"] --> tgt["SQL<br/>target"]
    end
    old[("RavenDB<br/>read only")] --> src
    tgt --> sql[("SQL Server or PostgreSQL<br/>plus the checkpoint table")]
    tgt --> bod[("Body store<br/>filesystem, Blob or S3")]
```

- **Both persisters load into one ServiceControl process**, each in its own `AssemblyLoadContext`, and both are live during the copy.
- **The engine knows neither database.** It works only through `IMigrationSource` and `IMigrationTarget`, in categories, *cursors* and counts, so it can be tested on its own and expanded in the future.
  - The source maps each category to what it reads, and lists the settings it reads with where each came from.
  - The target maps each category to where it writes and how to count it.
  - Each side adds its own startup checks.
  - The engine passes the cursor from one side to the other without looking inside it.
  - RavenDB to SQL is the only supported pair, but the engine does not depend on it.
- **The source reuses the instance's existing RavenDB settings**, so an existing customer configures nothing new for it. Leave them in place when switching `ServiceControl/StorageType`.

### A migration from start to finish

[The instructions](ravendb-to-sql-migration-instructions.md) define the migration steps.

- **The [free abort](#going-back-to-ravendb) window runs from the first `--start-data-migration` invocation until ServiceControl opens.** A successful command does not end this window; starting ServiceControl does.
- **While required data is still copying, none of ServiceControl's own clean-up runs**: the retention sweep, the purge API, the heartbeat settings sync and throughput collection. The offline command never starts the host, and normal startup refuses while a required category is unfinished.

### Retention during migration

While any category is unfinished, SQL retention deletes nothing. `RetentionSweeper` reads every checkpoint through `IMigrationCheckpointStore` before it records a start or deletes a row, on the hourly tick, in `SweepNow` and in `TryStartManualSweep`. A checkpoint whose state is not `IsFinished` pauses it, including an unknown category. Not started, in progress, blocked, halted, complete with errors and paused categories are unfinished. A database with no checkpoints is not paused. A restart pauses and resumes from the persisted checkpoints alone. The `Migration/Acknowledged` settings row plays no part: retention resumes once every category is finished, whether or not an administrator has acknowledged the migration.

The check happens before the sweeper takes its single-flight lock. An unfinished category causes the check to log and return without recording a run, so `GetStatus` reports not running. `TryStartManualSweep` returns `Error` with a reason, and the controller maps it to 400.

Each read records whether any category is unfinished in the state of `RetentionSweepCustomCheck`. While it is set the check fails immediately, before it considers sweep failures, and warns that the database may grow while retention is paused. The message says to Complete or Abandon the unfinished categories.

A failed read deletes nothing and leaves the recorded pause unchanged. The hourly path logs the error and tries again on the next tick, and the manual path throws.

## Design

### Supported locations

The copy goes from RavenDB, through the ServiceControl host, to SQL, because documents must be reshaped into tables and ServiceControl's persisters already know both sides. So the host must reach both ends, and distance matters.

| | Supported locations |
| --- | --- |
| RavenDB source | Embedded on the host (Windows installations only), self-hosted on the network (container, VM or bare metal), or RavenDB Cloud |
| SQL target | SQL Server or PostgreSQL on the host, on the network, in a container, or managed (Azure SQL, Amazon RDS, Google Cloud SQL) |
| Body store | Wherever the target is configured to put bodies: filesystem, Azure Blob or S3. Small text bodies stay in the database. This choice is made at the same time as the database move |

| Route | What to expect |
| --- | --- |
| On-prem to on-prem | The common case, and the fastest: embedded or self-hosted RavenDB to SQL on the same host or network |
| On-prem to cloud | Works. Each batch is a round trip, so write latency adds up per batch |
| Cloud to on-prem | Works. The customer pays egress on everything copied, mostly archived messages and their bodies |
| Cloud to cloud | Works, but only sensible when ServiceControl runs next to one of them. A host on-prem between two clouds pulls every byte down and pushes it straight back up |

**Requirements:**

- The host reaches the RavenDB source, the SQL target and the body store at the same time.
- The SQL database is new and empty: only the schema `--setup` created.
- Both RavenDB databases, primary and throughput, are on one server or cluster. The migration opens both through one `IDocumentStore`, and so does the licensing component.
- A SQL Server target has Full-Text Search installed, because message search needs it. `--setup` fails without it, and the stock SQL Server container image does not include it. PostgreSQL needs nothing extra.
- Transient failures on a managed target are retried by default.

**Not supported:**

- Any server-to-server copy: backup and restore, RavenDB ETL or replication, or an external pipeline.
- A host that can reach only one database at a time, so no staged move through an offline copy.
- An embedded RavenDB source when ServiceControl runs in a container. Reading an embedded database means starting a RavenDB server process, and the container image does not include one.
- Primary and throughput RavenDB databases in different places.
- Any source other than RavenDB, or any target other than a ServiceControl SQL persister.

### What data moves

There are nineteen *categories*: fifteen required and four optional.

| Category | Kind | Why |
| --- | --- | --- |
| Recent errors, retry-issued failed messages, and failed messages that hold a retry claim, with bodies | Required | The recent errors, in every status, are in SQL when ServiceControl opens, so the events and requests that name the newest messages find them, see [Recent errors](#recent-errors). Issuing a retry removes the expiry, so retry-issued messages never age out. Leave one behind and the retry confirmation finds no row to resolve, so the message stays missing even though the retry succeeded. A message of any other status and age that still holds a retry claim copies with it, with its groups, body and claim. The category id is `RecentAndRetriedFailedMessages`, see [Progress and checkpoints](#progress-and-checkpoints). A delayed retry confirmation for an unresolved message whose claim a re-failure removed is not covered, an accepted edge case, see [Writing to SQL](#writing-to-sql) |
| Message redirects | Required | |
| Known endpoints, with the monitored flag | Required | The flag is part of the endpoint row |
| Endpoint settings | Required | Copied after known endpoints |
| Notification settings | Required | |
| Licence trial end date | Required | |
| Licensing endpoint records | Required | The per-endpoint rows in the throughput database |
| Throughput history | Required | Copied after licensing endpoint records, because each day's row hangs off one |
| Retry operations, unacknowledged and historic | Required | One category, because RavenDB holds both lists in one document |
| Licensing report masks | Required | |
| Uploaded licensed endpoint details file | Required | Nothing recomputes it. Losing it means downloading it again from the licence portal and uploading it again |
| Subscriptions | Required | |
| Integration events still waiting to be sent | Required | Each is an event a subscriber has not received yet. There are only any if the old instance fell behind or could not reach the broker. They are sent once ServiceControl opens, later than they would have been, except a `MessageFailed` event for an older message that is not retry-issued, holds no claim and is archived, resolved or not yet copied (see [Rows removed after the copy](#rows-removed-after-the-copy)). RavenDB sends them in no particular order anyway, so no ordering is lost |
| Custom checks, with their last status | Required | Not every check reports again. An endpoint that is down never does, and a check with no repeat interval reports only when its endpoint starts. Leaving one out could hide a known failure until that endpoint restarts. Results of the six checks the RavenDB persister runs about its own database, matched on id and category, are left out, as harmless skips |
| Failed error imports, with bodies | Required | Messages taken off the error queue but not ingested. They exist nowhere else and never expire. After the move the "Error Message Ingestion" custom check keeps flagging them and `--import-failed-errors` imports them into SQL. Importing them on RavenDB first is better still |
| Unresolved failed messages, with bodies | Optional | Starts when ServiceControl opens and copies whatever the age of the message, because an operator is waiting on each one. It has no window. A message the required category already copied, because it holds a retry claim or is one of the recent errors, counts as already present, and the copy leaves its row, groups, body and claim as they are. An existing SQL row always wins, see [Writing to SQL](#writing-to-sql). Group retry, archive and unarchive act only on the messages copied so far, an accepted edge case |
| Group comments | Optional | Starts when ServiceControl opens and copies in the background, and only after the unresolved failed messages category is Done or Abandoned. It has no window. A comment is missing from SQL until this copy reaches it. Blank comments are not copied. Retention is paused until every category is finished. After that, a sweep removes a copied comment on a group with no failed message in SQL, see [Rows removed after the copy](#rows-removed-after-the-copy) |
| Event log | Optional | The history behind the ServicePulse activity feed. On a busy instance it holds a row for every failure, retry and submission |
| Archived and resolved failed messages, with bodies | Optional | The biggest category by far, and most of the copying time |

**Never copied, because nothing needs them:**

- RavenDB index definitions.
- In-flight retry, archive and unarchive work: `RetryBatches`, `RetryBatchNowForwardings`, `ArchiveOperations`, `UnarchiveOperations`, `ArchiveBatches` and `UnarchiveBatches`. The offline command refuses while any of these documents remain. Stopping ServiceControl does not finish persisted work; restart on RavenDB, let the operations finish, stop it, and retry migration. Retry batches resume when ServiceControl starts. An archive or unarchive operation resumes only when the same group action is requested again; if that is impossible, contact Particular support.
- The `ConnectedApplications` document, written only by versions 6.0 and 6.1. Nothing has read it since 6.2.
- Broker and audit service version details, which refill on the next throughput collection.
- Failed message edit locks, which stop one failed message being edited twice. See [Values that change or merge in SQL](#values-that-change-or-merge-in-sql).
- Heartbeat state, which neither persister stores. It is rebuilt in memory, so monitoring after the move behaves as after any restart.

**Written new by the copy rather than copied:**

- Retry claims in `FailedMessageRetries`. A claim ties a message to the retry that sent it. The copy writes one for each message it inserts that RavenDB still held a claim for, whatever the status of the message, so a retry by id sends or holds back a message just as it did before the move.

### Recent errors

- **The required failed message category copies every failed message RavenDB last modified at or after the newest unresolved message's last-modified time minus one hour, in every status,** with its bodies and groups. There is no upper bound. The hour is fixed and no setting changes it. It is not a measure of when a message failed: any write to the document, such as a retry, an archive or an unarchive, moves its last-modified time. A message modified exactly at the cutoff is recent.
- **The anchor is the newest unresolved message's RavenDB last-modified time,** found by the source reader itself. Every ServiceControl instance is stopped while the source is copied, so nothing ingests or changes a message. Reads, restarts, resumes and retries find the same anchor unless RavenDB expiration removes the newest unresolved message. Expiration can move the cutoff earlier or leave no unresolved message. A resumed read does not revisit message ids before its cursor, so its copied set can differ from a fresh read or count. Nothing is stored for the anchor and no clock is read. With no unresolved message the recent set is empty, and the retry-issued messages and claim holders still are, whatever their age.
- **A message is read and counted once,** whether it is recent, retry-issued or holds a retry claim, and its claim copies with it. Reading through the index or through the full read gives the same set. The target count of this category is the whole failed message table, which is the copied set only while ServiceControl is stopped and nothing else has written to it. After ServiceControl opens it includes live and optional rows, so it is not a category count then.
- **A pending `MessageFailed` event is protected only when its message is a recent error, a retry-issued message or a claim holder.** There is no separate check of the events. An event for any other older message is not protected, see [Rows removed after the copy](#rows-removed-after-the-copy).
- **The optional unresolved copy inserts only the rows that are missing.** It does not update a recent row or its claim, and it counts the row as already present.

### Optional data windows

- **Each windowed optional category copies only rows from its *copies-from date* to the newest:** events raised since then, or messages last changed since then, which for an archived or resolved message is normally when it was archived or resolved. The copy walks from the newest row to the oldest and stops at the date. The unresolved failed messages and the group comments have no date, and the copy takes every unresolved message however old.
- **The date of a windowed category is set when ServiceControl starts the category, and an administrator can move it in ServicePulse.** `--start-data-migration` sets nothing for the optional categories.
- **The default date is one retention period back, from the start of that UTC day**: `ServiceControl/EventRetentionPeriod` for the event log, `ServiceControl/ErrorRetentionPeriod` for archived and resolved messages. So by default everything RavenDB still holds is copied. ServicePulse does not offer an earlier date, because the first retention sweep after the migration deletes older rows.
- **To skip a windowed category, abandon it in ServicePulse.** A category that has already started keeps the rows it copied.
- **The checkpoint stores the date as a *window* back from when the category started**, so a restart copies the same range rather than one that has slid forward.
- **An administrator can move the date from the Data migration page in ServicePulse**, in either direction, until the whole background copy is Finished. Nothing is read twice:
  - A later date stops the walk sooner. The rows already copied stay in SQL, including any from before the new date.
  - An earlier date continues the walk from where it reached, back to the new date. A Done category goes back to Copying.
  - A Failed category keeps its state, and the new date applies after a retry. The event log cannot be retried, so a Failed event log takes no new date.
  - The page offers dates from the start of the UTC day one retention period ago up to when ServiceControl first opened on SQL, because RavenDB holds no newer rows.

### Data that changes shape

- **Event log items, historic retry operations and pending integration events get new numbers.** Nothing refers to the old ones, so this is safe. For historic retry operations and pending integration events, the log says so once per category, in an information line.
- **Other values change or merge on the way into SQL.** Each is listed under [Values that change or merge in SQL](#values-that-change-or-merge-in-sql), with the line the log shows for it.
  - A row copied with a changed value logs a warning starting `Changed <source id> in category <category> on the way into SQL:`, followed by what changed and what was kept.
  - A row merged into another logs a warning starting `Merged <source id> in category <category> into a row with the same key:`, naming both keys, the source row kept, or the row SQL already held, and the source row dropped.
  - The category's summary at the end of the copy counts both, apart from the rows already present, for example `Subscriptions: 14 copied (0 changed), 0 already present, 1 merged, nothing skipped`. The summary is a warning when anything was changed or merged. The counts cover only the current run: a category resumed after a crash counts only the changes and merges of the run that finished it, and counts earlier merges as already present.
  - The summary's already present count leaves out the merged rows. If the copy reports more merged rows than SQL found already present in total, the summary adds a warning naming both counts, because the copy's prediction of which keys SQL treats as equal then disagrees with SQL.
  - The per-row lines are written after each batch commits. If the process stops between a batch's commit and its log lines, those lines are lost. A resumed copy does not repeat them, because it finds those rows already present.

### Skipped rows

Every skipped row is counted under a reason. When each copy pass of `--start-data-migration` ends, the console lists the rows that pass skipped: each fault skip with its category, id and reason, and the harmless skips as a count per category and reason.

> [!IMPORTANT]
> Outside a container, the log file of the run, `migration-<yyyy-MM-dd-HHmmss>.txt`, has a warning for every skipped row, harmless skips included, with its category, id, reason and detail. A log level above Warning drops these lines. In a container the log goes to the console, so there the console output is the only record. Keep the log file or the console output, and look the rows up in RavenDB while you still have it.

A skip is one of three kinds:

- **Fault, a retry can fix it.** Something outside the data went wrong. Fix the cause and retry.
- **Fault, no retry can fix it.** The RavenDB document cannot become a SQL row, so a retry skips it again. Only [abandoning](#retry-and-abandon) gets past it.
- **Harmless.** A row SQL never stores, such as a blank group comment, or a result of a check the source's own storage runs about itself (the RavenDB source flags its own checks, and the target skips flagged rows).

A value SQL can hold only after changing it is not a skip. Those rows are copied, and are listed under [Values that change or merge in SQL](#values-that-change-or-merge-in-sql).

Verify and the startup refusal name each skip by the reason in the first column.

**"Fault skips" a retry can fix:**

| Reason | What it means | Categories |
| --- | --- | --- |
| `BodyUnreadable` | A message body that cannot be read after three tries. The whole message is skipped, because a message with no body is worse than none | Failed messages |

An error from the SQL target skips no row. It stops a required category, which is then Failed. An optional category stays copying with the error on its row, and the next start resumes it.

**"Fault skips" no retry can fix:**

| Reason | What it means | Categories |
| --- | --- | --- |
| `BodyMissing` | A message body that RavenDB does not hold. The whole message is skipped. In every failed message category, a message that RavenDB expiration deletes between the copy reading it and reading its body is skipped as `BodyMissing`. Abandoning then loses nothing more, because RavenDB has already deleted the message. A retry also gets past it | Failed messages |
| `UnparseableUniqueMessageId` | A `UniqueMessageId` that is not a GUID. It is the key, the ServicePulse URL and the retry key, so it is never regenerated | Failed messages |
| `NoProcessingAttempts` | A failed message with no processing attempts, so nothing to fill its required failure time, failing endpoint and exception from | Failed messages |
| `RequiredValueMissing` | A row missing a value SQL requires, such as a known endpoint with no name, or a failed message with no failing endpoint address to retry to | Every category except endpoint settings, group comments and the four settings categories |
| `ValueTooLong` | A text value too long for its SQL column, such as a failed message id or failing endpoint address over 450 characters, or a subscription's message type or address. Cutting it would change a key or send retries to the wrong address. The skip names the column and the length | Any category |
| `MalformedValue` | A value of the wrong type, such as a `TimeSent` that is not a date. On PostgreSQL, also a text value holding the character U+0000, which PostgreSQL cannot store | Failed messages for a wrong type; any category for U+0000 |

**Harmless skips:**

| Reason | What it means | Categories |
| --- | --- | --- |
| `BlankGroupComment` | A blank group comment, which SQL never stores | Group comments |
| `SourceStorageCheck` | A result of one of the six checks the RavenDB persister runs about its own database, such as index lag or free disk space, matched on the check's id and category. Only a RavenDB primary instance reports these checks, so nothing updates them after the move. A check that reuses one of these ids under another category is copied, such as a RavenDB audit instance's dirty memory check | Custom checks |

`Unknown` is not a reason of its own. It stands for a reason that a newer ServiceControl recorded and this build cannot name. It counts as a fault a retry can fix, because the rows behind it may be a real loss. Run `--start-data-migration` from the newer build to see the reason named in its verify step.

- **Any fault skip makes the category [Failed](#failed-categories)**, even one. Harmless skips leave it Done.
- **A malformed document does not stop the copy.** It is skipped and counted, and the rest of the category carries on. If skips pass the [early-stop threshold](#failed-categories), the category stops where it is, and abandoning it then gives up every unread row too. Raise the threshold or fix the cause, and retry.
- **Endpoint settings for an endpoint ServiceControl does not know are copied, not skipped.** ServiceControl removes them itself shortly after it opens.
- **Rows older than a category's copies-from date are not skips.** They are not part of the copy.
- **Rows RavenDB deletes when they expire before the copy reads them are not skips.** Only archived or resolved failed messages and event log items expire, plus some unresolved messages from 6.18 or earlier (see [Rows removed after the copy](#rows-removed-after-the-copy)).
  - Archived, resolved and event log rows past retention are copied, see [Rows removed after the copy](#rows-removed-after-the-copy). In any failed message category, a message that RavenDB deletes between the copy reading it and reading its body is a `BodyMissing` fault skip. RavenDB deletes expired documents only once every `ServiceControl/ExpirationProcessTimerInSeconds`, 10 minutes by default, so the copy can still read a message that expired up to that long ago. With the default copies-from date, the oldest archived and resolved messages keep expiring while the copy runs, so this can happen to any of them. To avoid it, [turn off document expiration](ravendb-to-sql-migration-instructions.md#before-you-start).
  - If the message a stopped copy was at expires before the next start, the category stops with an error naming the missing id. A retry gets past it.
  - The event log and the archived and resolved messages do not stop when the row they were at expires. Their walk resumes with the next older row. Rows that expired before the walk reached them are lost, not skipped.
  - A copies-from date inside the retention period by more than the whole copy takes keeps the background copy clear of RavenDB's expiry sweep. The default date is not. SQL retention does not delete during the copy.

### Startup checks

In this order, cheapest first. `--start-data-migration` prints one line for each: `[ok]`, `[FAIL]` or `[skip]`, then the check's name, and for some checks what it checked against, in brackets.

1. Source and target are the supported pair, RavenDB to SQL. Answered from settings alone. `--start-data-migration` refuses a RavenDB target, because RavenDB is only ever the source.
2. `ServiceControl/RetryHistoryDepth` is above zero. At zero or less, the first completed retry after the migration deletes the whole copied retry history.
3. The SQL schema is current. This also refuses a database upgraded without `--setup`.
4. Until a required category has started copying: the SQL database holds no ServiceControl data. `--setup` writes none, but even one plain start of ServiceControl writes rows. Copying into a database that already served on SQL would mix the two.
5. Message body storage is writable. The probe body it writes is deleted again.
6. The SQL target opens.
7. The RavenDB source opens:
   - an embedded server starts;
   - on an external server, the client certificate is in date and an `https://` address has one, checked before the first request;
   - an external server is at least the RavenDB client's version;
   - both databases load, within 5 minutes each on an embedded source.

   If every required category is already Done or Abandoned, the offline command goes on without the source: this check shows `[skip]` with the error, verify is skipped, and the command exits with 2. Normal startup does not need the source; only the online copier opens it.

8. The source holds no persisted retry batches, forwarding marker, archive operations or batches, or unarchive operations or batches. The check names an example document from each unfinished family. Completed retry history and outstanding retry claims do not cause this refusal. It runs only in the offline command. If persisted operations remain, start ServiceControl on RavenDB again, let them finish, stop it, and rerun `--start-data-migration`.

The first `[FAIL]` stops the run and says why. The checks after it show `[skip]`.

```mermaid
flowchart LR
    A["--start-data-migration: checks pass?"] -->|No| X["Command fails<br/>ServiceControl stays stopped"]
    A -->|Yes| B["Copy every required<br/>category"]
    B --> C["All Done<br/>or Abandoned?"]
    C -->|No| X
    C -->|Yes| D["Command exits 0:<br/>operator starts ServiceControl"]
    D --> E["Start ServiceControl:<br/>the optional categories<br/>start by themselves"]
```

- **The host also stays closed** if a second instance is writing the same checkpoints.
- **When ServiceControl opens**, the target is marked as opened, which ends the [free abort](#going-back-to-ravendb).
- **Once it has opened, a RavenDB outage does not stop it.** Only the background copy needs the source then, so ServiceControl opens anyway, and the optional categories [wait for the source](#failed-categories) to come back.

### Reading from RavenDB

- **The source opens RavenDB read-only**: connect, check the version, stop. It never runs RavenDB's database setup, and it refuses any write request.
- **Both source databases are opened through one `IDocumentStore`**, which is why they must be on the same server or cluster.
- **Upgrade on RavenDB first**, so the build doing the copy is the one that last ran against the source. Nothing checks this.
- **Distance to the source sets the pace.** Each message body is one round trip, and they are not batched. Egress out of RavenDB Cloud is billed to the customer.

### Writing to SQL

- **A failed message is written as one row**, with its status unchanged. Its older attempts are dropped, see [Values that change or merge in SQL](#values-that-change-or-merge-in-sql).
- **An existing SQL row always wins.** The copy never updates a row and counts an existing row as already present, not as a skip. When ingestion created the row first, its attempt count and first failure time can omit earlier RavenDB failures, and it can hold an older payload than RavenDB's newest attempt. These outcomes are accepted.
- **The copy accepts unlikely races with live operations.** A delayed retry confirmation can be consumed before an unresolved message whose claim a re-failure removed arrives, leaving it unresolved, unless the message is among the recent errors. A queued edit-and-retry is discarded if its original message has not arrived.
- **Bodies are immutable and written only if absent.** The body store keeps one body per `UniqueMessageId`, and each backend refuses to replace one that exists: the file system through an exclusive move, Azure Blob and S3 through a conditional upload. The first writer wins, so a body the copy stores just before ingestion does is the body that stays. That is safe only because every attempt of one message carries the same body bytes, which ingestion already assumes. An S3-compatible store that ignores `If-None-Match` falls back to a check followed by an unconditional upload, which can replace a live body.
- **A failed message keeps its failure groups and its last-modified time**, so filtered lists show the same messages as before. A failure group with no id is the exception, see [Values that change or merge in SQL](#values-that-change-or-merge-in-sql).
- **`UniqueMessageId` keeps its value** but becomes a `uniqueidentifier`. It is the primary key, the ServicePulse URL, the retry key and the body key.
- **`StatusChangedAt` is rebuilt.** For archived and resolved messages it is `@expires` minus the current `ServiceControl/ErrorRetentionPeriod` (wrong if that changed, see [Values that change or merge in SQL](#values-that-change-or-merge-in-sql)), or the newest attempt's time when RavenDB holds no expiry. For unresolved and retry-issued messages it is the newest attempt's time, because the column is `NOT NULL`.
- **Bodies go through `IBodyStoragePersistence`**, which handles compression and the body store. The copier keeps a body inline when it is within `ServiceControl/MaxBodySizeToStore` (102,400 bytes by default), as ingestion does.
- **Throughput rows are written directly, and each day's count is added to the stored count**, as ServiceControl's own throughput write adds it. Endpoints whose names the SQL key treats as one have their counts for a day summed into one row: SQL Server compares names under the key column's own collation, and PostgreSQL compares them as its deterministic collations do, character for character. A resumed copy cannot double-count, because each batch and its checkpoint commit together. The copied rows also stop the collectors gathering the same days again.

### Batch size

- **Batch size comes from the database.** SQL Server divides its parameter budget by the column count, PostgreSQL uses a flat 50 rows.
- **Pause an optional category in ServicePulse if the copy competes with production.** There is no enable switch. To give up its data, abandon it there.

### Progress and checkpoints

The checkpoint is one row per category in the SQL database, created by `--setup`. It holds the category's *state*, cursor, counts, timings and last error, the window a windowed category's copies-from date counts back from, and a version number that catches a second writer. `--start-data-migration` also saves the RavenDB row count of a required category, which gives the progress percentage. Each time the copier opens its source, before it copies, it estimates the row count of every optional category it is about to copy that has no total, from a RavenDB index or the collection statistics, without reading a document, and the checkpoint keeps it as the category's total. A stale, disabled or changed index gives no total, and ServicePulse then shows no percentage for that category.

```mermaid
sequenceDiagram
    participant E as Engine
    participant S as RavenDB
    participant T as SQL
    loop each batch
        E->>S: Read rows after the cursor, and their bodies
        E->>T: Write rows + new counts + new cursor
        Note over T: One transaction
        E->>E: Stop as Failed if too much of this run was skipped
    end
    E->>T: Settle as Done or Failed
```

- **Progress never gets ahead of the data.** Rows and cursor commit together, so a restart never skips rows that were not written.
- **A crash or a pause costs only the batch in flight.** Rerun `--start-data-migration` for required data. For optional data, resume the copy from ServicePulse, or restart ServiceControl. The copier resumes from the committed cursor.
- **A batch read twice is counted once.** Rows already in SQL come back as *already present*, never as copies or skips, so every category is safe to run twice.
- **Every skip has a reason, or the save is refused.**
- **A second writer is caught, not merged.** Each save carries the version it read, so two hosts pointed at one database cannot interleave.
- **A copy stopped between two categories still shows the ones it never reached.** Each start first saves a *not started* row for every category it will copy.
- **Only the copier, `--start-data-migration` and ServicePulse write the checkpoint.** The copier writes the row that starts each optional category this build can copy when ServiceControl opens, and it skips a category that already has a row, so a restart starts nothing twice. ServicePulse writes an optional category's row to pause, resume, retry or abandon it, or to move its copies-from date, and only after the running copy has stopped, so it never writes at the same time as the copier. A cancel from ServicePulse is written by the copier, once the running batch has stopped. `--migration-status` and `GET /api/migration` only read it.
- **Unless document expiration is turned off in RavenDB, as the instructions recommend, RavenDB keeps deleting expired rows while a category is paused**, so a long pause loses the oldest rows of the category's range.

### Failed categories

A category is *Failed* when something went wrong. What it copied stays committed, and it stays Failed, with the reason, until you [retry or abandon](#retry-and-abandon) it.

**What makes a category Failed:**

- **Any fault skip by the end of the category**, even one.
- **Too many fault skips in this run, which stops it early:** more than 5% of the rows processed so far *and* more than 100 rows (`ServiceControl/Migration/HaltThresholdPercent`, `ServiceControl/Migration/HaltThresholdMinimum`). Below that, a category runs to the end, so you see every bad row in one pass.
- **The category's own counts not balancing:** every row read must be copied, skipped or already present.
- **In a required category only, an exception or a stall of 30 minutes with nothing committed**, such as the body store unreachable, a certificate expired, the source or target down, or the disk full. The error and the cursor are recorded.

**What does not make it Failed:**

- **Harmless skips.**
- **A shutdown or a crash.** The category stays Copying. The next `--start-data-migration` invocation resumes required data; the next ServiceControl start resumes optional data.
- **An exception or a stall in an optional category**, including a RavenDB outage. The error shows in ServicePulse and in status, and a resume in ServicePulse or the next start carries on from the cursor. If it keeps coming back, abandon the category, or cancel the background copy.

**What a Failed category costs:**

- **The other categories still run**, so one fix-and-retry covers them all. A category that depends on a Failed one waits.
- **A Failed required category** keeps ServiceControl closed until it is retried to Done or abandoned. That is deliberate: opening the host is the point of no return.
- **A Failed optional category** leaves the instance running with that slice missing, and stops the migration being finished. For the unresolved failed messages that slice is the unresolved backlog, which then exists only in RavenDB.

Some losses still leave a category Done. Nothing counts RavenDB during the copy, so a read that ends early still ends Done, and only verify finds it afterwards.

### Categories that depend on another

A category in `MigrationCategoryRegistry` can depend on another category in one of two ways:

- **Data link** (`MustFollow` with `MustFollowIsDataLink`): the child's rows need the parent's rows. The child waits until the parent is finished, and abandoning the parent abandons the child. Endpoint settings depend on known endpoints this way, and throughput history depends on licensing endpoint records.
- **Order only** (`MustFollow` alone): the child waits until the parent is Done or Abandoned and then copies all its rows. A child row whose parent row never reached SQL is copied anyway, and a sweep removes it after the migration finishes, see [Rows removed after the copy](#rows-removed-after-the-copy). Group comments depend on unresolved failed messages this way.

Order only copies rows that the sweep later deletes, so it suits only a child with few rows. Group comments qualify: RavenDB holds at most one comment per failure group, and the number of groups grows with the number of distinct failure classifications, not with the number of failed messages. A new category whose rows depend on another category's rows must use a data link if its row count can grow with the parent's, or filter its rows against SQL while it copies. The engine has no such filter, so the change that adds such a category also adds the filter.

### Retry and abandon

`--start-data-migration` offers retry and abandon for each Failed required category, in its *Failed categories* step. Without a console it takes the answer from an argument instead.

| Choice | Argument | Works on | What it does |
| --- | --- | --- | --- |
| `r`, retry now | `--retry=<category>` | A Failed required category | Resets it, then copies it again in the same run. An argument is used once per run |
| `a`, abandon | `--abandon=<category>` | A Failed required category | Gives up on what it has not copied, and on any category whose rows hang off it. What they copied stays in SQL. Final |
| `s`, stop | none | | Ends the run with exit code 1. The next run comes back to this step |

An optional category is retried or abandoned in ServicePulse, not by a command. A Failed optional category stays Failed until then, and `--migration-status` shows it.

**To retry:**

1. Read the reason. The run shows why the category failed, with the skip reasons, and the copy lists each fault skip by id when it ends. `--migration-status` shows the skip count and any error, but not the skip reasons.
2. Fix the cause. It is usually outside the migration: the body store unreachable, a certificate expired, the source or target down, or the disk full.
3. Answer `r`, or stop and run `--start-data-migration` again once the cause is fixed.

An optional category that an error left copying resumes by itself on the next start.

**What a retry does:**

- **It re-reads the whole category from the start**, leaving rows already in SQL alone. Every body is read again, so a retry takes about as long as the first copy.
- **Historic retry operations, pending integration events and throughput history** are deleted first. The first two get new keys on every insert, and throughput history adds each day's count to the stored one, so a re-read would copy them a second time. The retry deletes what the category copied, in the same save as the reset. This is safe because all three are required, so the target started empty and ServiceControl has not opened on it. Once ServiceControl has opened on the database, a retry of any of them is refused and deletes nothing.
- **The event log cannot be retried.** It also gets new keys, but it copies after ServiceControl opens, when copied rows cannot be told apart from live ones. It can only be abandoned.

**To abandon:**

- **The run offers abandon for a Failed required category.** The run shows what is lost, and you type `ABANDON` to confirm. An `--abandon` argument does not ask.
- **Abandon a required category only after a copy has failed and a retry did not help.** Until ServiceControl first opens on SQL, going back to RavenDB loses nothing.
- **Abandoning cascades** to throughput history (from licensing endpoint records) and endpoint settings (from known endpoints), and the run names each before you confirm. Group comments are not abandoned with unresolved failed messages, but they stay Waiting until the unresolved failed messages are Done or Abandoned.
- **Cancel in ServicePulse abandons every optional category that is not finished in one step**, including any never started, without stopping ServiceControl.
- **A category that failed only on [skips no retry can fix](#skipped-rows) should be abandoned, not retried.** If it stopped early at the threshold, raise the threshold and retry first, because abandoning gives up every unread row too.

> [!IMPORTANT]
> Abandon is final. Nothing goes back for an abandoned category, so it is right when the data is not worth the outage, and wrong if picked by accident.

### Controlling the background copy

The background copy is steered from the Data migration page in ServicePulse, which calls the main instance: `GET /api/migration` for the status, `POST /api/migration/categories/{categoryId}/start`, `/pause`, `/resume`, `/retry` and `/abandon` for one optional category, `POST /api/migration/cancel` and `POST /api/migration/acknowledge` for the whole background copy, and `PUT /api/migration/categories/{categoryId}/copies-from` for a date. Reading the status needs the `error:migration:view` permission, and every change needs `error:migration:manage`.

- **Start begins one optional category that has no row.** ServiceControl starts every optional category this build can copy when it opens, with no date, so a windowed category copies from one retention period back, see [Optional data windows](#optional-data-windows). A category starts in registry order, and group comments wait until the unresolved failed messages are Done or Abandoned. A category the build cannot copy stays unstarted, and a start from ServicePulse is refused for it.
- **Pause stops one category at its committed cursor**, and the other categories carry on. The pause is the category's stored state, so it survives a restart and a crash.
- **Resume carries on from the committed cursor.** It also restarts a category that stopped on an error, such as a RavenDB outage, without a restart of ServiceControl.
- **Retry reads a Failed category again from the start.** A windowed category keeps its date. The event log cannot be retried, see [Retry and abandon](#retry-and-abandon).
- **Abandon gives up the rest of one category.** It is final, and what the category copied stays in SQL.
- **Cancel abandons every optional category that is not finished**, in one step, including a Failed one and one never started. The request is written to SQL first. The copier then stops the running batch, writes the Abandoned rows and clears the request. After a crash in between, the next start finishes the cancel. Cancel is final, and ServiceControl stays on SQL.
- **Acknowledge dismisses a finished background copy.** It is accepted only while the phase is Finished, and answers 409 with outcome `not_available` otherwise. ServiceControl stores a `Migration/Acknowledged` stamp in the SQL settings table, and `GET /api/migration` then reports phase None with no actions. The checkpoint rows stay, so `--migration-status` and verify still read them.
- **A date change** applies as described under [Optional data windows](#optional-data-windows). A date cannot change once the whole background copy is Finished, acknowledged or being cancelled. It also cannot change on a category that has not started or is Abandoned, or on a Failed event log.
- **Every change stops a running copy before it writes, and starts it again after.** So a change reworks at most one batch. When the copy does not stop within 30 seconds, the change is refused, nothing is written, and the page asks to try again.
- **The page shows one phase for the whole background copy**: None on an instance that never migrated, Not started when no optional category is left to copy but some were never started, Copying, Failed, Paused, Waiting when what is left cannot be copied by this build or configuration, Cancelling, or Finished when every optional category is Done or Abandoned and the copy has not been acknowledged. An acknowledged copy reports None. Each category lists the actions it accepts, so ServicePulse never offers an action the instance refuses.
- **Every action is recorded in the event log, which ServicePulse shows on the Events page, and in the audit log.** The event log entry names the action and the category. Skipped rows are not listed there. `GET /api/migration` counts them per reason on each category, and the ServiceControl log has a warning for each skipped row with its id and reason, see [Skipped rows](#skipped-rows). The event log also shows each category ServiceControl starts when it opens.

> [!IMPORTANT]
> Finish or cancel the background copy before you upgrade ServiceControl. Nothing checks that the build that resumes a paused category is the build that last ran against RavenDB.

### Ingestion workers

- **An `--error-ingestion-only` worker never runs the copy, and never serves the migration API.** It does not read the cancel request either; only the main instance does. On RavenDB it is refused, because only SQL can scale out.
- **On SQL it starts only when every required category is Done or Abandoned**, based on SQL checkpoints. Otherwise it refuses and names each required category still outstanding. Optional categories still copying do not hold it back.
- **Every SQL writer runs that check**, because ingesting into a part-copied database would make going back a loss.
- **`--import-failed-errors` on SQL runs the same check**, because it writes failed messages too.
- **A worker or import that passes the check marks the target as opened**, which ends the free abort, because going back would lose what it wrote.

> [!IMPORTANT]
> **Stop workers before running `--start-data-migration`, and restart them only after the main host has opened.** A worker cannot detect a migration before its first checkpoint exists, so nothing stops a worker that starts before then.

### Going back to RavenDB

**While ServiceControl is closed**, RavenDB is still the source of truth, because the migration writes nothing to it. This is the *free abort*. RavenDB's own expiration still runs unless you disabled it.

- **To go back:** point `ServiceControl/StorageType` back at RavenDB, and start. You lose the copy, not your data.
- **To try again later:** start from a new, empty SQL database (`--setup`).

> [!IMPORTANT]
> Never reuse the old copy. It would skip every category already finished and miss anything RavenDB received since. Nothing detects the reuse, because it looks exactly like a normal resume.
>
> **Once ServiceControl opens**, new failed messages go to SQL and there is no way back. You can only finish the migration.

- **Every SQL start checks the checkpoint table.** An unfinished required category keeps the host closed until `--start-data-migration` finishes it. An optional category that has started and not finished runs on the online copier, and does not stop ServiceControl opening. With nothing outstanding, ServiceControl does not open RavenDB.

**Keep RavenDB until every category is Done or Abandoned.** Before ServiceControl opens, nothing can start without it. After that, the optional categories wait for it. If RavenDB is lost before the migration is finished, restore it to finish the migration, or abandon or cancel what is left of the background copy in ServicePulse.

### The offline command

`--start-data-migration` is the one command for the offline part. It runs with ServiceControl and every ingestion worker stopped, never starts the host, and asks before it does anything that cannot be undone. It first asks you to confirm that everything is stopped. Then it numbers only the steps that apply to the state it finds, so running it again continues from where the migration is:

| Step | What it does | When it runs |
| --- | --- | --- |
| Configuration | Prints every value the migration will use and where it came from, with passwords masked, then asks "Is this correct?" | Every run |
| Checks | Runs the [startup checks](#startup-checks), one line each | Every run |
| Rows to copy | Counts each required category that is not finished, then names the optional categories that copy in the background | Until every required category is Done or Abandoned |
| Start the copy | Asks "Start the copy?". Nothing is copied before the answer | Before the copy has started |
| Copying required data | Copies each required category with progress, then lists the rows it skipped | Until every required category is Done or Abandoned |
| Failed categories | Offers [retry, abandon or stop](#retry-and-abandon) for each Failed required category | When one is Failed |
| Verify | Compares RavenDB with the rows the copy read. When no required category is `INCOMPLETE`, names the optional categories that still have to copy | Every run that gets this far |

- **No migration data is written before "Start the copy?"**, so a run that stops there leaves the SQL database as it was. The probe body of the body storage check is the one write, and it is deleted again. This is how to see the counts before booking the outage.
- **How the rows step counts.** It reads every required category in full, as the copy reads it. The recent and retried failed messages are read through a RavenDB index, so the archived and resolved messages outside that set are not read. When the index is broken or incomplete, it reads every failed message instead. Counting failed error imports reads their bodies, because RavenDB keeps each one inside its document.
- **Progress** shows as one line per required category: rows done, the total from the rows step, and a percentage. In a console window the line is redrawn in place. When the output is redirected, or in a container, a new line prints at every 10%. A Done category shows 100% even when its count is below the total. The gap is usually rows RavenDB removed during the copy, such as rows past their retention, but a reader fault looks the same, so check a large gap. A Failed category shows its real share. When a category settles Done with fewer rows accounted for than the total, the log carries one warning that names both numbers and how many rows are missing.
- **Every question has an argument**, so the command runs without a console: `--non-interactive`, `--abandon=<category>` and `--retry=<category>`. With no console and no `--non-interactive`, the run fails at the first question and names the argument. It never waits.
- **Exit codes:** 0 when verify is clean. 1 when you answered no or stopped, a check failed, a category is Failed, verify found a category `INCOMPLETE`, or the run was cancelled. 2 when nothing is outstanding but verify found `ROWS NOT READ`, or verify could not run because RavenDB would not open.
- **The command logs to its own file** for each run, named `migration-<yyyy-MM-dd-HHmmss>.txt`, in the log folder of the instance. A run started in the same second as the one before adds to its file. The console carries only the steps, and the run names its log file when it ends. An argument the command refuses prints the reason and names no log file. In a container the log goes to the console.

**When each command can run:**

| Command | What it does | Opens RavenDB? |
| --- | --- | --- |
| `--start-data-migration` | The steps above | Yes. With every required category Done or Abandoned, it goes on when RavenDB does not open, and skips verify |
| `--migration-status` | Each category's state, the rows `--start-data-migration` counted (Total), progress as a share of that total (Done, which is 100% for a Done category; a gap below Total is usually rows the source removed during the copy, though a reader fault looks the same), last error, and for a Failed required category the arguments that retry or abandon it | No, so it runs any time |
| `GET /api/migration` | The same facts as `--migration-status`, plus the phase of the background copy and the actions each category accepts. ServicePulse polls it | No |

- **On an embedded source, stop the ServiceControl service before `--start-data-migration`.** A second RavenDB process cannot use a data directory the first one holds.
- **Verify reads every required category in full**, though not the bodies, after a copy and in a run that finds the required copy already settled, so it takes a while on a big instance.
- **In a container**, run each as a one-off `docker run` of the same image against an external RavenDB server.

**What verify compares:**

- **RavenDB against the rows the copy read, never against SQL now**, because normal use changes SQL rows within minutes of opening.
- **Verify judges only the required categories.** It counts RavenDB again after the copy rather than reusing the rows step counts, so a row that a writer left running adds behind the cursor shows as not read. ServicePulse shows the optional categories.
- **RavenDB holding more rows than the copy read means rows were never read.** Keep RavenDB. The same flag shows if something else wrote to RavenDB, such as an old instance still running on it.
- **RavenDB holding fewer is shown, not judged**, because expiry keeps deleting rows after the copy reads them. Expiry can also hide rows that were never read, because a deleted row and a missed row cancel out in the count.
- **Verify lists skipped rows by reason, and the rows each abandoned category never read.** Neither changes the exit code. Only rows not read make it exit 2 once nothing is outstanding, so a script stops for a person to read the report.

### Monitoring and settings

| Setting | Default | What it does |
| --- | --- | --- |
| `ServiceControl/Migration/HaltThresholdPercent` | `5` | Percentage part of the early-stop threshold |
| `ServiceControl/Migration/HaltThresholdMinimum` | `100` | Floor part of the early-stop threshold |

- **The source needs no new settings.** It reads the instance's existing RavenDB settings.
- **Settings are read fresh at every start**, except that a started windowed category keeps its stored window.
- **Progress of the required copy shows on the console of `--start-data-migration` and in `--migration-status`.** Outside a container, that command logs to its own file for each run, not to `logfile.txt`.
- **Progress of the background copy shows on the ServicePulse Data migration page, in the ServiceControl log and in `--migration-status`.** The event log, which ServicePulse shows on the Events page, records every action taken on the background copy. A category that fails and a RavenDB that cannot be reached show on the Data migration page and in the ServiceControl log, not in the event log. There is no migration custom check, but the retention custom check fails while any category is unfinished, see [Retention during migration](#retention-during-migration).
- **The page shows a percentage and the time left only when the source can estimate a category.** The copier estimates the rows from the category's copies-from date to the newest from RavenDB's indexes, without reading them, when it opens its source and before it copies, so a waiting category shows its total. A date change that makes the category read again clears its total, and the next run estimates the new range. When the source cannot give an estimate then, the engine estimates the category when it reaches it. The API never opens the source. The rate is the rows per second of the current run on the category the copier is running.
- **ServicePulse controls the background copy through the ServiceControl API**, see [Controlling the background copy](#controlling-the-background-copy). The required copy has no API, because ServiceControl is closed while it runs.

## Where the copy changes data

Each case below changes, merges or drops data, or lets a loss pass without failing a category.

### Values that change or merge in SQL

- **Attempt history collapses to the newest attempt.** SQL keeps the newest attempt and the attempt count, so only the newest attempt keeps its headers and exception. This is not logged and not counted as a change, because SQL keeps only the newest attempt for every message that failed more than once, by design.
- **A failure group with no id is dropped from its message, and a group with no title or type is stored with an empty one.** SQL keys a group by its id, so the message is missing from that group in ServicePulse, and a group retry or archive leaves it out. ServiceControl's classifiers always set an id, so this needs hand-made data. The log names each message, in a warning whose detail starts `Dropped the failure groups with no id` or `Stored an empty title or type for the failure groups that had none`.
- **Two failure groups of one message whose ids SQL treats as one key become one**, keeping the first group's title and type. ServiceControl never gives a message the same group twice. The log names each message, in a warning whose detail starts `Kept the failure group '<id>' titled '<title>' and dropped`.
- **Message redirects, subscriptions, pending retry operations, group comments and failed error imports merge when their keys match in SQL.** The copy keeps one row, counts the other as already present, and logs a warning starting `Merged <source id> in category <category> into a row with the same key:` naming both. On SQL Server the copy predicts these merges from the key column's collation settings for case, accents, kana type and width, plus SQL Server's trailing-space rule, and reports the merges those settings make. It compares text with .NET's culture rules rather than SQL Server's own tables, so an unusual character the two treat differently can merge without a line.
  - Redirects merge on source addresses the key column treats as equal. On SQL Server, by default, that includes addresses that differ only in case.
  - Subscriptions also merge when they differ only in message-type version, because the SQL key leaves the version out. The warning names the version and endpoint of the row kept and of the row dropped.
  - Pending retry operations with the same retry type and request id merge, keeping the latest. The warning names the source row kept and the one dropped, and each source id ends with that operation's completion time.
  - On SQL Server, group comments merge when their group ids differ only in trailing spaces. ServiceControl makes every group id from a GUID, so only a comment written on a hand-made group id can merge. PostgreSQL keeps both.
  - Failed error imports of the same message merge. Version 6.18 and earlier stored each failed import attempt as its own document, and SQL keeps one row per message. The copy keeps the first it reads, and for those documents RavenDB order is effectively random, so it can keep an older attempt's exception. The warning names both documents, or the stored row's failure time and this one's.
- **On SQL Server, endpoint settings whose names differ only in case, kana type or width merge into one row**, because the name column's default collation ignores all three. A column whose collation also ignores accents merges those too. PostgreSQL keeps both.
  - The copy keeps the setting whose name exactly matches a known endpoint, because ServiceControl deletes the other. Otherwise it keeps the first in RavenDB order, which is effectively arbitrary.
  - The choice is made within one batch of up to a thousand. Across batches, the first one met wins.
  - The copy logs a warning starting `Merged EndpointSettings/<name>` that names both names and the one kept.
- **A message type over 450 characters is cut to its last 450 characters**, as ingestion does. The row is copied, not skipped. The log names each message, in a warning whose detail starts `Cut the message type from <length> characters to its last 450`.
- **On SQL Server, licensing endpoints whose names differ only in trailing spaces become one row**, and a day both counted holds the sum. PostgreSQL keeps both.
  - The copy keeps the endpoint it meets first, counts the other as already present and logs a warning starting `Merged <source id> in category LicensingEndpoints` naming both. Within one batch the endpoint met first is the one whose source id sorts first, and an endpoint SQL already holds is met before any in the batch.
  - A key column whose collation also ignores, for example, accents, kana type or width makes one row in the same way, a day holds the sum of every endpoint the column treats as one, and the copy logs the same warning for it.
- **`StatusChangedAt` is wrong for an archived or resolved message if `ServiceControl/ErrorRetentionPeriod` changed since RavenDB stamped it.** It is off by the difference, but the message still ages out of SQL when RavenDB would have deleted it. The log names each one whose time comes out after the copy or before its last attempt, in a warning whose detail starts `Its RavenDB expiry minus ServiceControl/ErrorRetentionPeriod gives`. A smaller difference shows in neither, so no line names it.
- **An archived or resolved message with no RavenDB expiry takes its last attempt as the time its status changed.** SQL ages it out counting from that attempt. The log names each one, in a warning whose detail starts `It is Archived with no RavenDB expiry` or `It is Resolved with no RavenDB expiry`.
- **Failed message edit locks are not copied.** On RavenDB, an edited message that fails again can never be edited again. After the move it can be edited once more. The log names each resolved message that had one, in a warning whose detail starts `RavenDB holds an edit lock for it`.
- **A failed message's sending and receiving endpoints are rebuilt from its headers** when RavenDB hands back the stored endpoint without its type, following ingestion's own rules on the same headers. A message whose headers name no endpoint gets none. No log line names these messages.
- **A failed error import's failure time is when RavenDB last modified its document**, because RavenDB stores no failure time for an import. ServiceControl never changes an import after storing it, so this is when the import was stored. No log line names imports for this. A missing exception or body is stored empty, and the log names each such import, in a warning whose detail starts `Stored an empty exception`, `Stored an empty body` or `Stored an empty exception and an empty body`.

### Rows removed after the copy

- **After every category is finished, a retention sweep removes a copied group comment whose group has no failed message in SQL**, because the sweep deletes a comment whose group has no row. The group has none when its messages are archived or resolved and were not copied, when they are gone from RavenDB, when the copy skipped them, or when the copy of the unresolved or archived and resolved messages was abandoned. Retention is paused while any category is unfinished, so a comment survives while the messages of its group are still copying. The copy names each comment on a group with no copied failed message, in a warning starting `Changed GroupComment/<group id> in category GroupComments on the way into SQL: The group '<group id>' has no copied failed message`, which also quotes the whole comment. A comment whose group holds only archived or resolved messages past retention usually gets that warning too, because group comments copy before the archived and resolved messages. The first sweep deletes those messages and the comment with them.
- **Archived and resolved failed messages and event log items past their retention period when copied, or that pass it before the migration finishes, are copied and then deleted.** They show in ServicePulse until the first retention sweep after every category is Done or Abandoned, which deletes them with their bodies. One a user unarchives before that sweep is kept.
- **A `MessageFailed` event still waiting to be sent for a message outside the recent errors, retry-issued messages and claim holders is lost when the message is archived, resolved or not yet copied.** ServiceControl looks the message up when it sends the event. Archived and resolved messages last modified before the cutoff arrive only with the background copy, so the lookup finds nothing, and the event is deleted with no log line. RavenDB would have sent it. The same lookup can fail for an older unresolved message the background copy has not reached yet. The required copy covers the events for messages last modified at or after one hour before the anchor, with no upper bound, or messages that are retry-issued or hold a claim. Nothing covers the rest.
- **Unresolved messages from version 6.18 or earlier can expire during the copy.** On those versions, a message that failed again after being archived or resolved kept its expiry. One deleted before the copy reads it is not copied and not counted. No log line names these messages.

## Further reading

- [The instructions](ravendb-to-sql-migration-instructions.md): how an operator runs the migration.
- [System diagram](migration-system-design-diagram.svg): which class does what.
