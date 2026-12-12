# Migration Engine: Instructions

> [!NOTE]
> Production copying remains blocked until the complete migration ships. `--start-data-migration` reports that copying is unavailable, and `--migration-status` refuses with the same message.

This page is the success path for moving the data of a ServiceControl error instance from RavenDB to SQL Server or PostgreSQL, with troubleshooting for each point where the migration can stop. It is written for an engineer who walks a customer through the steps. The ServiceControl executable provides the offline command and the online copier, so no separate tool is needed. [The migration overview](ravendb-to-sql-migration-overview.md) explains how the migration works and why. The audit and monitoring instances are not migrated.

## How the migration runs

You prepare the instance on RavenDB, run `--start-data-migration` with ServiceControl stopped (the outage), start ServiceControl on SQL, and watch the background copy in ServicePulse until every category is Done or Abandoned. The overview explains [what data moves](ravendb-to-sql-migration-overview.md#what-data-moves) and what [each category state means](ravendb-to-sql-migration-overview.md#when-something-goes-wrong-you-decide-what-happens-next).

> [!IMPORTANT]
> Until ServiceControl opens, you can go back to RavenDB and lose nothing. After it opens, you cannot go back.

The steps below follow this path:

```mermaid
flowchart TD
    subgraph prepare["ServiceControl runs on RavenDB"]
        S1["1. Upgrade ServiceControl"]
        S2["2. Create an empty SQL database and run --setup"]
        S4["3. Check the row counts and book the outage"]
        S1 --> S2 --> S4
    end

    subgraph outage["ServiceControl stopped: the outage"]
        S6["4. Stop ServiceControl and every ingestion worker, then run --start-data-migration"]
        Q1{"Did --start-data-migration exit with 0?"}
        Fix["Correct the reported cause"]
        Back["Go back: set StorageType to RavenDB and start ServiceControl"]
        S6 --> Q1
        Q1 -->|"No: a check failed, a category is Failed, or you stopped"| Fix --> S6
        Q1 -.->|"Give up: nothing is lost"| Back
    end

    subgraph online["ServiceControl open on SQL: no way back to RavenDB"]
        S7["5. Start ServiceControl"]
        S8["6. Watch the optional copy in ServicePulse"]
        Ctl["Pause, resume, retry or abandon a category, change how far back it copies, or cancel the copy, from ServicePulse"]
        S9["7. The migration is finished when every category is Done or Abandoned: acknowledge it in ServicePulse"]
        S7 --> S8 --> S9
        S8 -.-> Ctl -.-> S8
    end

    S4 --> S6
    Q1 -->|Yes| S7
```

## Before you start

Check the customer's setup against the [supported locations and requirements](ravendb-to-sql-migration-overview.md#supported-locations). Two requirements are easy to miss:

- A SQL Server target needs Full-Text Search, because message search needs it. `--setup` fails without it, and the stock SQL Server container image does not have it. PostgreSQL needs nothing extra.
- If ServiceControl runs in a container, RavenDB must be an external server. The container image cannot open an embedded database.

Get the data ready:

- Let retries finish where you can. The outage copies every retry-issued message, every message that holds a retry claim, and the last hour of failed messages. A retry, archive or resolve after the newest failure lands in that set, and if it is large it will extend the required outage window. The overview explains [how the cutoff is found](ravendb-to-sql-migration-overview.md#recent-errors), and the one case where a large archive makes the outage longer.
- Run `--import-failed-errors` while the instance is still on RavenDB. These are messages that ServiceControl took off the error queue but could not store. The migration copies them either way, but imported ones arrive as ordinary failed messages.
- Let retry, archive and unarchive operations finish on RavenDB before you stop ServiceControl. The offline command refuses to copy while any is unfinished, and stopping ServiceControl does not finish it. See [RavenDB holds unfinished operations](#ravendb-holds-unfinished-operations).
- Turn off document expiration on the primary RavenDB database. This is recommended, not mandatory, because it gives a steadier copy. Expiration keeps deleting old messages and event log items during the copy, which can skip a message or stop a category until you retry it. A normal start on RavenDB turns expiration back on, so do this after ServiceControl last runs on RavenDB, which is after step 3 if you run it:
  1. Stop ServiceControl.
  2. For an embedded database, start ServiceControl with `--maint`, with `ServiceControl/StorageType` still set to RavenDB. Maintenance mode runs RavenDB so that Studio can reach it, and it does not turn expiration back on.
  3. In RavenDB Studio, [turn off document expiration](https://docs.ravendb.net/6.2/studio/database/settings/document-expiration) for the primary database.
  4. [Backup RavenDB](https://docs.particular.net/servicecontrol/storage/ravendb/backup-sc-database).
  5. Stop maintenance mode.

  If you go back to RavenDB later, the next normal start turns expiration on again.

Keep these settings as they are:

- Keep `ServiceControl/RetryHistoryDepth` above 0. If it is 0 or less, the migration refuses to start, because the first completed retry after the move would delete all the copied retry history.
- Do not change `ServiceControl/ErrorRetentionPeriod` or `ServiceControl/EventRetentionPeriod` until the migration is finished. The migration uses them to decide which rows are too old to copy. A change does not move the date that a started category copies from, but it changes how long SQL keeps the rows, so SQL can delete copied rows soon after the copy writes them.

## Keep the RavenDB settings

The source reuses the RavenDB settings that the instance already has, so you add no settings for it. Keep these settings in the configuration of the instance, also after you change `ServiceControl/StorageType` to SQL Server or PostgreSQL.

| Setting | Environment variable | What it is |
| --- | --- | --- |
| `ServiceControl/RavenDB/ConnectionString` | `SERVICECONTROL_RAVENDB_CONNECTIONSTRING` | The address of an external RavenDB server. Leave it unset for an embedded database. |
| `ServiceControl/DbPath` | `SERVICECONTROL_DBPATH` | The data directory of the embedded database. |
| `ServiceControl/RavenDB/DatabaseName` | `SERVICECONTROL_RAVENDB_DATABASENAME` | The primary database. The default is `primary`. |
| `LicensingComponent/RavenDB/ThroughputDatabaseName` | `LICENSINGCOMPONENT_RAVENDB_THROUGHPUTDATABASENAME` | The throughput database. The default is `throughput`. |
| `ServiceControl/RavenDB/ClientCertificatePath` or `ServiceControl/RavenDB/ClientCertificateBase64`, with `ServiceControl/RavenDB/ClientCertificatePassword` | `SERVICECONTROL_RAVENDB_CLIENTCERTIFICATEPATH` and so on | The client certificate for a secured external server. |
| `ServiceControl/ErrorRetentionPeriod` | `SERVICECONTROL_ERRORRETENTIONPERIOD` | Required. ServiceControl does not start without it. |

In an environment variable, you can leave out the `SERVICECONTROL_` prefix. You cannot leave out the `LICENSINGCOMPONENT_` prefix.

## Step 1: Upgrade ServiceControl

> [!IMPORTANT]
>
> - Upgrade the instance to the latest version in the usual way, and keep it on RavenDB. The version that copies the data must be the version that last ran against RavenDB.
> - Start the upgraded instance on RavenDB once, and let RavenDB finish indexing. The background copy walks RavenDB indexes that the new version defines, and the migration cannot create them, because it only reads RavenDB. `--start-data-migration` refuses to copy while one of these indexes is missing or unusable, see [An index the background copy reads is not usable](#an-index-the-background-copy-reads-is-not-usable). Once ServiceControl has opened on SQL, the only remedy for a missing index is to abandon the category, see [A background category stops with an index error](#a-background-category-stops-with-an-index-error).
> - Do not start ServiceControl on the new SQL database until step 5. If ServiceControl starts on the new database before `--start-data-migration`, it writes rows to the database, and the migration then refuses that database. If this happens, start again from a new, empty database.
> - Do not run ServiceControl on RavenDB again between two runs of the copy, because rows that change there after they were copied are not copied again.

## Step 2: Create an empty SQL database

1. Create a new database on SQL Server or PostgreSQL.
2. In the configuration of the instance, set `ServiceControl/StorageType` to `SQLServer` or `PostgreSQL`.
3. Set `ServiceControl/Database/ConnectionString` to the new database.
4. Set `ServiceControl/MessageBody/StorageType` to `FileSystem`, `AzureBlob` or `S3`, and set the settings for that storage type.
5. Run `ServiceControl.exe --setup`. This creates the SQL schema, which includes the table where the migration saves its progress.

## Step 3: Check the row counts

Run the offline command once before the outage, and answer no at "Start the copy?". It shows the configuration, runs the checks and counts the rows of each required category, but writes nothing to SQL. The only write is a test body that the body storage check writes and deletes. You can use the same SQL database afterwards.

1. Stop ServiceControl.
2. Run `ServiceControl.exe --start-data-migration`, as in [step 4](#step-4-run-the-offline-command).
3. Answer `n` at "Start the copy?".
4. Set `ServiceControl/StorageType` back to RavenDB, and start ServiceControl. Set it to `SQLServer` or `PostgreSQL` again before step 4.

Use the row counts of the required categories to plan the outage. The failed message count includes the [recent errors](ravendb-to-sql-migration-overview.md#recent-errors), which have no window setting. Give the old instance time to send its pending events before the outage, because a `MessageFailed` event that is still waiting when you stop ServiceControl is sent only for some messages, see [rows removed after the copy](ravendb-to-sql-migration-overview.md#rows-removed-after-the-copy).

## Step 4: Run the offline command

1. Stop ServiceControl and every ingestion worker.
2. Run `ServiceControl.exe --start-data-migration` from the instance installation folder. In a container deployment, run the command in a [one-off container](#run-a-command-in-a-container) against the same databases.
3. Answer its questions. The command numbers its steps, and shows only the steps that apply to this run:
   - First it asks you to confirm that ServiceControl and every ingestion worker are stopped.
   - Configuration: it shows every value the migration uses and where each came from, with passwords masked, and asks "Is this correct?".
   - Checks: it runs the startup checks and shows `[ok]`, `[FAIL]` or `[skip]` for each. The first `[FAIL]` stops the run, see [A startup check fails](#a-startup-check-fails).
   - Rows to copy: it counts the rows of each required category that is not finished.
   - Start the copy: it asks "Start the copy?". Nothing is copied before you answer yes.
   - Copying required data: it copies each required category and shows its progress. When the copy ends, it lists the skipped rows: each row skipped as a fault with its id and reason, and the harmless skips as a count. The log file of the run also has a warning for every skipped row, harmless skips included, with its id, reason and detail, unless the log level is above Warning. In a container the log goes to the console, so keep the console output.
   - Failed categories: if a required category is Failed, it asks you to retry it, abandon it or stop, see [A category is Failed](#a-category-is-failed).
   - Verify: it counts the RavenDB rows again and compares them with the rows the copy read. This reads every required category once more, so it adds to the outage. It judges only the required categories. ServicePulse shows the optional ones.
4. If the command fails or you stop it, correct the reported cause. Run `--start-data-migration` again to resume. The next run continues from where the migration is, and skips the steps that do not apply.

The command exits without starting ServiceControl. It exits with 0 when the required data is copied and verify is clean. Then start ServiceControl. It exits with 1 when you answer no or stop, a check fails, a category is Failed, or the run is cancelled. It exits with 2 when nothing is outstanding but verify found rows that the copy did not read.

Outside a container, the command logs to its own file for each run, named `migration-<yyyy-MM-dd-HHmmss>.txt`, in the log folder of the instance next to `logfile.txt`. In a container, the log goes to the console.

## Step 5: Start ServiceControl

After the offline command completes successfully, start the ServiceControl service or container. ServiceControl detects the migration from SQL checkpoints, starts every remaining category it can copy, and copies them in the background.

> [!IMPORTANT]
> Do not start any `--error-ingestion-only` worker until the offline command succeeds and the main ServiceControl instance opens. A worker cannot detect a migration before its first checkpoint exists.

If ServiceControl or a worker refuses to start, see [ServiceControl or a worker will not start](#servicecontrol-or-a-worker-will-not-start).

## Step 6: Copy the optional data in ServicePulse

ServiceControl is open and works as usual while the optional categories copy. It starts every optional category by itself, so you start nothing. A started category carries on after a restart. A restart starts no category twice, and never starts one you abandoned.

The unresolved failed messages and the group comments have no date, so every unresolved message is copied however old. Group comments wait until the unresolved failed messages are Done or Abandoned, see [A category shows Waiting](#a-category-shows-waiting). The event log and the archived and resolved failed messages copy from a date, which defaults to one retention period ago, so everything RavenDB still holds is copied. The overview explains the [copy windows](ravendb-to-sql-migration-overview.md#optional-data-windows). If you do not want a category, abandon it in ServicePulse. It keeps any rows it copied before you did.

You can see the progress in four places:

- The Data migration page in ServicePulse. It shows the phase of the background copy, each category with its state, counts and last error, and the actions you can take. The Dashboard shows a banner while the copy is outstanding.
- The Events page in ServicePulse. It lists each action taken on the background copy: a start, pause, resume, retry, abandon, cancel, acknowledge or date change. A failure or a RavenDB outage is not an event. It shows as the error of the category.
- The ServiceControl log.
- The output of `--migration-status`, or `GET /api/migration`. Neither opens RavenDB, so you can use them at any time.

From the Data migration page, an administrator can:

- Start an optional category that has no row. ServiceControl starts every category it can copy when it opens, so this applies only to a category it could not start then.
- Pause a category. It stops at the next batch, and the other categories carry on. The pause survives a restart of ServiceControl. If document expiration is still on in RavenDB, RavenDB keeps deleting data older than its retention while a category is paused, so do not pause for longer than you must.
- Resume a paused category. It carries on from where it stopped. Resume also restarts a category that stopped on an error, for example because RavenDB could not be reached.
- Retry a Failed category. It copies the category again from the start. The event log cannot be retried.
- Abandon a category. The rows it copied stay in SQL, and the rest are not copied. This is final.
- Cancel the background copy. Every optional category that is not Done becomes Abandoned, including any you never started, and the migration is finished. This is final, and ServiceControl stays on SQL.

These actions need no restart and no one-off container. ServicePulse shows the buttons only to users who may take the action, and only for the actions the category accepts at that moment. [Controlling the background copy](ravendb-to-sql-migration-overview.md#controlling-the-background-copy) describes each action.

| Action | Permission | Roles that hold it |
| --- | --- | --- |
| See the Data migration page and the Dashboard banner | `error:migration:view` | `reader`, `writer`, `admin` |
| See the error text of a stopped category | `error:migration:manage` | `admin` |
| Start, pause, resume, retry or abandon a category, change its date, or cancel the background copy | `error:migration:manage` | `admin` |

### To change how far back a category copies

The event log and the archived and resolved failed messages show the date they copy from and how far back the copy has got. An administrator can change the date until the whole background copy is Finished.

1. Open the Data migration page in ServicePulse.
2. On the card of the category, select **Change date**.
3. Pick the day to copy from. The earliest day the dialog accepts is one retention period ago, because SQL deletes older rows soon after they are copied. The latest is the day ServiceControl first opened on SQL, because RavenDB holds no newer rows.
4. Read what the change does, and confirm it.

A later date stops the copy of that category sooner. The rows it already copied stay in SQL, including any from before the new date. An earlier date continues the copy from where it reached, back to the new date, and a Done category goes back to Copying. If the copy is running, it stops and starts again with the new date. If the category is paused, the date applies when you resume it.

A Failed category takes a new date only when it can be retried, and the date applies after the retry. The event log cannot be retried, so a Failed event log keeps its date. An Abandoned category keeps its date too.

If the copy slows down your production work, pause the category in ServicePulse and resume it later. Abandon it only if you do not want its data.

> [!IMPORTANT]
> Retry or abandon a Failed optional category in ServicePulse. No command does it. Until you do, it stays Failed, and `--migration-status` shows it.

> [!IMPORTANT]
> Finish or cancel the background copy before you upgrade ServiceControl. Nothing checks that the version that resumes a paused category is the version that last ran against RavenDB.

SQL retention deletes nothing until every category is Done or Abandoned, including while a category is Failed or Paused or has not started, so the SQL database grows past the retention period during that time. See [SQL retention is paused](#sql-retention-is-paused).

Keep RavenDB running until every category is Done or Abandoned. If RavenDB goes down after ServiceControl opens, ServiceControl keeps running, see [RavenDB cannot be reached after ServiceControl opened](#ravendb-cannot-be-reached-after-servicecontrol-opened).

## Step 7: Finish the migration

The migration is finished when every category is Done or Abandoned. ServicePulse and `--migration-status` show it. Finished checkpoints remain in SQL. SQL retention resumes at its next hourly check, without waiting for an acknowledgement.

An administrator acknowledges the finished migration from the Data migration page, or with `POST /api/migration/acknowledge`. Acknowledging hides the Data migration page, its nav item and the Dashboard banner. The checkpoints stay, so `--migration-status` still shows them. Acknowledge is available only when the migration is finished.

To check the required data again, stop ServiceControl and run `--start-data-migration`. Every required category is Done or Abandoned, so it shows the configuration, runs the checks and verifies. The two checks on the RavenDB data, for unfinished operations and for the indexes, show `[skip]`, because this run copies nothing. Then start ServiceControl.

Verify gives each required category a verdict: `OK`, `ABANDONED, loss accepted`, `ROWS NOT READ` or `INCOMPLETE`. It also lists the skipped rows by reason, and the rows that each abandoned category did not read. Merged and changed rows are not listed. Each one is a warning in the log of the copy run that merged or changed it, and that run's summary counts them. The overview explains [what verify compares](ravendb-to-sql-migration-overview.md#the-offline-command).

Verify sets the exit code:

- 1 while a required category is Failed or still copying, and when the run cannot read the checkpoints.
- 2 when nothing is outstanding but rows were not read, so read the report before you remove RavenDB. It is also 2 when the run cannot open RavenDB, and then it does not verify.
- 0 otherwise. Skipped and abandoned rows are listed but do not change the exit code.

Verify reads all the data in RavenDB again, but not the message bodies. On a large instance this takes time, and ServiceControl is stopped during that time.

If verify shows `ROWS NOT READ`, keep RavenDB. Those rows are only in RavenDB. RavenDB can show fewer rows than the copy read when nothing is wrong, because RavenDB deletes old rows.

## If something goes wrong

### A startup check fails

The offline command shows `[FAIL]` next to the check, prints why it failed, and stops. The checks after it show `[skip]`. Nothing is copied. Correct the cause, then run `--start-data-migration` again. Before the copy has started, you can test your correction and answer no at "Start the copy?". The overview lists the checks [in the order they run](ravendb-to-sql-migration-overview.md#startup-checks).

| Check shown | What it means | Action |
| --- | --- | --- |
| `this build carries the whole migration` | The build refuses production copies. | Keep the instance on RavenDB. |
| `the source and target are the supported pair` | `ServiceControl/StorageType` is RavenDB. RavenDB is only ever the source. | Set `ServiceControl/StorageType` to `SQLServer` or `PostgreSQL`. |
| `the retry history depth will not empty a migrated table` | `ServiceControl/RetryHistoryDepth` is 0 or less. | Set it to a positive number, or clear it to use the default of 10. |
| `the target schema is current` | The message reads `The database is missing <n> schema migration(s)`. | Run `ServiceControl.exe --setup` against the SQL database. |
| `the migration target holds no ServiceControl data` | The message reads `The database already holds ServiceControl data in ...`. ServiceControl has already run on it. | Create a new database, run `--setup` against it, and run `--start-data-migration` before you start ServiceControl on it. |
| `message body storage is writable` | The body storage did not accept the test body, or did not return it. | Check the `ServiceControl/MessageBody/StorageType` settings and that the host can reach the body storage. |
| `the migration source opens` | RavenDB would not open. | See [Errors from the RavenDB source](#errors-from-the-ravendb-source). |
| `RavenDB holds no unfinished retry, archive or unarchive operations` | RavenDB holds operation documents. | See [RavenDB holds unfinished operations](#ravendb-holds-unfinished-operations). |
| `RavenDB indexes the background copy reads are usable` | An index the background copy walks is missing, from another version, errored, disabled, or does not hold every document. | See [An index the background copy reads is not usable](#an-index-the-background-copy-reads-is-not-usable). |

### RavenDB holds unfinished operations

The offline command makes this refusal before it copies anything. The refusal reads `The RavenDB database '<name>' holds unfinished operations`, and names the unfinished operation families and an example document id from each. The migration does not copy active operation state. Completed retry history and outstanding retry claims do not cause this refusal.

1. Set `ServiceControl/StorageType` back to RavenDB.
2. Start ServiceControl.
3. Let retry batches resume when ServiceControl starts. An archive or unarchive operation resumes only when you request the same group action again. If that is impossible, for example because no failed messages remain in the group, contact Particular support. Do not delete the leftover documents yourself.
4. Wait until the retry, archive and unarchive operations finish.
5. Stop ServiceControl.
6. Set `ServiceControl/StorageType` back to the SQL target.
7. Run `--start-data-migration` again.

If the refusal persists, contact support rather than deleting operation documents. A batch document can remain without its operation document.

### An index the background copy reads is not usable

The offline command makes this refusal before it copies anything. It checks the two indexes that the background copy walks: `EventLogItems/ByRaisedAt` for the event log, and `FailedMessageViewIndex` for the archived and resolved failed messages. The migration only reads RavenDB, so it cannot create or repair an index.

- `The RavenDB index ... is missing or was deployed by another version of ServiceControl`: this version was not started on RavenDB, as [step 1](#step-1-upgrade-servicecontrol) asks.
  1. Set `ServiceControl/StorageType` back to RavenDB.
  2. Start ServiceControl.
  3. Wait until RavenDB has finished indexing.
  4. Stop ServiceControl.
  5. Set `ServiceControl/StorageType` back to the SQL target.
  6. Run `--start-data-migration` again.
- `The RavenDB index ... is Error` or `The RavenDB index ... is Disabled`: RavenDB Studio shows why. Fix or enable the index there, wait until RavenDB has finished indexing, and run `--start-data-migration` again.
- `The RavenDB index ... holds ... of the ... documents in ...`: RavenDB could not index some documents, so the background copy would leave them out. RavenDB Studio lists the documents it could not index. Fix them in RavenDB, wait until RavenDB has finished indexing, and run `--start-data-migration` again.

An index that is still indexing does not cause this refusal. The check shows `[ok]` with the index in brackets, for example `(EventLogItems/ByRaisedAt is still indexing, and the background copy of EventLog waits for it)`. RavenDB keeps indexing while ServiceControl is stopped, so this only delays the background copy.

### ServiceControl or a worker will not start

ServiceControl refuses to start on SQL while a required category is unfinished. The start fails with `The required copy did not finish, so ServiceControl cannot start yet, and nothing has been lost.` A worker, or an `--import-failed-errors` run, fails with `A copy into this database has not finished, so ... will not start and nothing has been lost.` Both messages name each unfinished category with its state, its copied and skipped counts and its error. A category that waits for another says which one.

1. Stop ServiceControl and every ingestion worker.
2. Run `--migration-status`. It shows the state of every category, and says that ServiceControl will not start until each unfinished required category is Done or Abandoned.
3. Resolve each Failed category, see [A category is Failed](#a-category-is-failed).
4. Run `--start-data-migration` again, and start ServiceControl when it exits with 0.

Normal startup never resumes an unfinished required copy. The overview explains [how workers check this](ravendb-to-sql-migration-overview.md#ingestion-workers).

### Another ServiceControl writes the same database

Only one main ServiceControl instance may run against a database. A second writer shows up in three ways:

- The offline command stops with `The required copy stopped because another writer saved a migration checkpoint for this instance`. Stop the other instance and run `--start-data-migration` again. The copy resumes from its last committed batch.
- An optional category stops with the log warning `Optional category <id> stopped, because something else saved its migration row. A second ServiceControl on the same database can cause this.` Stop the other instance, then resume the category in ServicePulse.
- ServicePulse refuses an action with `Another writer saved the checkpoint of <category> first, so nothing was changed.` Stop the other instance and take the action again.

### A category is Failed

A category becomes Failed when it cannot copy rows, or when an error stops it. The rows that it already copied stay in SQL. A restart does not change a Failed category. The overview explains [what makes a category Failed](ravendb-to-sql-migration-overview.md#failed-categories).

What you see:

- The offline command shows the Failed category with its copied and skipped counts, its skip reasons and its error, and asks you to choose.
- `--migration-status` shows the state as `Failed (Halted)` or `Failed (CompleteWithErrors)`, with a `last error:` line when an error stopped the category. For a required category it also prints the command to run.
- ServicePulse shows an optional category as Failed. `has_error` is true for every reader, and an administrator also sees `last_error`.

The error text tells you the cause:

- `Halted: <n> of <m> rows skipped in this run exceeds the configured threshold of 5% and 100 rows.` Too many rows were skipped as faults, so the copy stopped early. Fix the cause, or raise `ServiceControl/Migration/HaltThresholdPercent` or `ServiceControl/Migration/HaltThresholdMinimum`, then retry. Abandoning the category gives up every row it has not read, not only the skipped ones.
- `Halted: <category> committed nothing for 30 minutes, so it was stopped.` The source or the target stopped responding during a required copy. You cannot change the 30 minutes. Check that RavenDB and the SQL database both respond, then retry.
- `<ExceptionType> at cursor <cursor>: <message>`, or `at the start` in place of the cursor. An exception stopped a required category. Correct the cause and retry.
- No error text, with skipped rows. The category reached its end with rows skipped as faults. The run lists each one with its id and reason. The overview explains the [skip reasons](ravendb-to-sql-migration-overview.md#skipped-rows). A retry fixes `BodyUnreadable`. A skip that no retry can fix needs an abandon.

When a required category is Failed, the offline command asks you to choose:

- `r`: retry it immediately. The run copies the category again from the start.
- `a`: abandon it.
- `s`: stop. The run exits with 1. When you run `--start-data-migration` again, it comes back to this choice.

Without a console, pass `--retry=<category>` or `--abandon=<category>`. If neither names the Failed category, the run stops with exit code 1. Each `--retry` is used once per run, so a category that fails again stops the run.

These choices cover the required categories only. Retry or abandon an optional category in ServicePulse. The overview explains [retry and abandon](ravendb-to-sql-migration-overview.md#retry-and-abandon).

#### To retry a category

1. Read why the category failed. The run shows the reason with the skip reasons, and lists the rows it skipped as faults when the copy ends. `--migration-status` shows the skip count and any error, but not the skip reasons.
2. Correct the cause. It is usually outside the migration, for example the body storage cannot be reached, a certificate expired, a database is down, or a disk is full.
3. Answer `r`. You can also stop, correct the cause, and run `--start-data-migration` again.

An optional category that an error left copying is not Failed and needs no retry, see [A background category stops with an error](#a-background-category-stops-with-an-error).

#### To abandon a category

1. Answer `a`.
2. Read the warning. When you abandon a category, the categories that depend on it are abandoned too, and the warning names them.
3. Type `ABANDON` to confirm. With `--abandon=<category>`, the run does not ask.

> [!IMPORTANT]
> Abandon is final. The rows that the category already copied stay in SQL, and the rest are not copied. Abandon a category when a retry cannot fix it, or when the data is not worth the time.

Abandon a required category only after a copy has failed and a retry did not help. Until ServiceControl first opens on SQL, going back to RavenDB loses nothing.

You can abandon an optional category at any time, for example to stop a large copy early. To give up every optional category that is not Done at once, cancel the background copy from ServicePulse instead.

### A background category stops with an error

An error in an optional category does not make it Failed. The category stays copying, and the copier does not retry it by itself.

What you see:

- The category shows as Waiting with `has_error` true. An administrator sees `last_error`, which reads `<ExceptionType> at cursor <cursor>: <message>. It stays copying and the next start resumes it from the cursor.`
- The ServiceControl log has `Optional category <id> stopped in this run, and the other optional categories carry on. Resume it from ServicePulse or restart ServiceControl to try it again`.
- `--migration-status` shows the state as `Copying (InProgress)` with a `last error:` line. Its last progress time is old, which means the category has stalled, not slowed down.

The copier moves on to the next category when one fails, and the other categories carry on. It reports Stopped (`copier.run_state` is `stopped`, and the copier has an error) only when the run ends. It then waits.

1. Correct the cause. It is usually that RavenDB or the SQL database cannot be reached, see [Errors from the RavenDB source](#errors-from-the-ravendb-source).
2. Resume the category in ServicePulse. ServicePulse offers Resume once the copier has stopped. Restarting ServiceControl does the same.
3. If the error keeps coming back, abandon the category, or cancel the background copy.

### A background category stops with an index error

The Data migration page shows one of these errors on the event log or the archived and resolved failed messages, and the category stops until you resume it:

- `The RavenDB index ... is missing or was deployed by another version of ServiceControl`: RavenDB does not hold the index this version walks, or holds an older definition of it. `--start-data-migration` refuses this before it copies, so the index changed on RavenDB after that check. Do not start ServiceControl on RavenDB to fix it, because ServiceControl has already written new data to SQL. Abandon the category.
- `The RavenDB index ... holds ... of the ... documents in ...`: RavenDB could not index some documents, so the copy would leave them out. RavenDB Studio lists the documents it could not index. Fix them in RavenDB and resume the category, or abandon it.
- `The RavenDB index ... is still catching up after ...`: the index was still being built when the copy waited for it. RavenDB Studio shows the indexing progress. Resume the category to wait again.

### RavenDB cannot be reached after ServiceControl opened

ServiceControl keeps running. The background copy stops, and the Data migration page in ServicePulse shows the error on the category:

- If RavenDB cannot be opened at the start of a run, each unfinished optional category reads `The RavenDB migration source could not be opened: <ExceptionType>: <message>. This category stays as it is, and the next start tries the source again.` The log has `The online migration cannot open its source. ServiceControl remains available. Resume a category from ServicePulse or restart ServiceControl to try again, or cancel the copy to abandon what is left.`
- If RavenDB goes down during a copy, the category that was copying shows the exception, see [A background category stops with an error](#a-background-category-stops-with-an-error).

When RavenDB is back, resume the category from ServicePulse. If RavenDB is not coming back, abandon the categories that are left, or cancel the copy.

### A category shows Waiting

Waiting is not an error when `has_error` is false and the category has no `last_error`. A category is Waiting for one of these reasons:

- The copier copies one optional category at a time, and it is on another one.
- The copier is not running. Every unfinished optional category shows Waiting then.
- The category must follow another. Group comments wait for the unresolved failed messages. `--migration-status` shows the state as `Copying (Blocked)`, and the log has `Category GroupComments did not run: it must follow UnresolvedFailedMessages, which is <state>`.

A Waiting category accepts the same actions as a copying one. It needs no action. If the category it follows is Failed or Paused, resume, retry or abandon that category. If `has_error` is true, see [A background category stops with an error](#a-background-category-stops-with-an-error).

### A category shows no percentage

Each time the copier opens its source, and before it copies, it estimates the rows of every optional category it is about to copy. A category that the copier has not reached already shows its total, for example `0 of y`.

When the source cannot estimate a category cheaply, for example because an index is stale, disabled or changed, the category shows its counts without a total or a percentage. The log has `Could not estimate how many rows category <id> copies, so its progress shows no total until a later run estimates it`. The engine estimates again when the copier reaches the category. A date change clears the total of a category that reads again, and the next run estimates the new range, so a paused category whose date changed shows no total until you resume it. None of this is an error.

### SQL retention is paused

SQL retention deletes nothing while any category is unfinished. That includes a Failed or Paused category and one that has not started. The database grows past the retention period until retention resumes.

What you see:

- The "ServiceControl Retention" custom check fails with `Retention is paused because there are unfinished database migration categories. The database may grow while retention is paused. Complete or Abandon these categories to resume retention.`
- The ServiceControl log has a warning `Retention is paused because there are unfinished database migration categories: <categories>.`
- The purge API answers `400` with status `error` and `Retention cannot run until these migration categories are Complete or Abandoned: <categories>.`

Retention resumes at the next hourly check after the last category is Done or Abandoned. It does not wait for the acknowledgement. If a category stays unfinished for a long time, resume, retry or abandon it in ServicePulse, or cancel the background copy. The overview explains [retention during migration](ravendb-to-sql-migration-overview.md#retention-during-migration).

### ServicePulse refuses an action

The action answers with a reason and changes nothing. These are the common ones:

- `The background copy did not stop within 30 seconds, so nothing was changed. Try again.` Every action first stops the running copy. Try the action again.
- `<category> cannot be retried, because its copied rows cannot be told from live ones once ServiceControl has opened on SQL. Abandon it to keep what was copied.` The event log cannot be retried.
- `<category> is Failed and cannot be retried, so a new date would never take effect. Abandon it to keep what was copied.` The event log is Failed and takes no new date.
- `The background copy is not finished, so there is nothing to acknowledge yet.` Acknowledge answers 409 until every category is Done or Abandoned.
- `The currently configured storage has no migration checkpoint store, so there is no background copy to control.` The instance runs on RavenDB, where an action answers 501.
- `Another writer saved the checkpoint of <category> first`, see [Another ServiceControl writes the same database](#another-servicecontrol-writes-the-same-database).

A cancel that stopped on an error stays pending. The page offers Cancel again, which retries the abandon that failed.

### The Data migration page is missing

The page needs the `error:migration:view` permission. It is also hidden when the instance runs on RavenDB, when the SQL database has no checkpoint rows, and after an administrator acknowledges a finished migration.

### You want to go back to RavenDB

You can go back to RavenDB without losing data only while ServiceControl is still closed:

1. Set `ServiceControl/StorageType` back to RavenDB.
2. Start ServiceControl.

You lose only the copy. To try the migration again later, start from step 2 with a new, empty SQL database.

> [!IMPORTANT]
> Do not use the old copy again. The migration skips the categories that it finished, and misses everything that RavenDB received after that.

After ServiceControl opens on SQL, you cannot go back. You can only finish the migration. The overview explains [going back to RavenDB](ravendb-to-sql-migration-overview.md#going-back-to-ravendb).

### RavenDB is gone

If RavenDB is lost while a required category is unfinished, you must restore RavenDB to finish the migration. Until then, the offline command stops at the check "the migration source opens". After ServiceControl opens, the optional categories wait for RavenDB, so you must restore it to finish them too, or abandon them or cancel the copy.

### Errors from the RavenDB source

The migration shows these errors when it cannot read RavenDB:

- `has no database named ...`: the database name in the setting that the message names is wrong. Correct that setting.
- `refused its client certificate access ...`: give that certificate Read access to the database, or use a certificate that already has this access.
- `is secured but no client certificate is configured`: the connection string starts with `https://`. Set `ServiceControl/RavenDB/ClientCertificatePath` or `ServiceControl/RavenDB/ClientCertificateBase64`.
- `is valid from ... to ..., which does not include now`: the client certificate expired, or it is not valid yet. Use a current certificate.
- `ServiceControl expects RavenDB Server version ... or higher`: the external RavenDB server is older than this version of ServiceControl supports. Upgrade the RavenDB server.
- `could not start a server for the embedded database ...`: the rest of the line gives the reason. Usually a ServiceControl instance still holds the data directory. Stop that instance and try again. The other reasons are a port that is already in use, and a missing RavenDB server.
- `did not finish loading within 5 minutes`: another process holds the embedded data directory, or the directory is damaged. You cannot change the 5 minutes.

## Commands and settings

The migration has two commands. `--start-data-migration` runs the offline part, and `--migration-status` shows each category's state. On an embedded source, stop ServiceControl before you run `--start-data-migration`, because only one RavenDB process can use the data directory. The overview lists [the commands and when they can run](ravendb-to-sql-migration-overview.md#the-offline-command), [retry and abandon](ravendb-to-sql-migration-overview.md#retry-and-abandon), and [every migration setting](ravendb-to-sql-migration-overview.md#monitoring-and-settings).

### Run without a console

`--start-data-migration` takes an argument for every question, so it can run from a script or in a container without `-it`:

| Argument | What it answers |
| --- | --- |
| `--non-interactive` | Answers yes to "Continue?", "Is this correct?" and "Start the copy?". Without it, a run with no console fails at the first question and names this argument. |
| `--abandon=<category>` | Abandons a Failed required category. You can give it more than once. |
| `--retry=<category>` | Retries a Failed required category, once per run. You can give it more than once. |

An argument also answers its question in a run with a console. The run still shows every step, every warning, and the answer it used. An argument that is not valid stops the run before the first step.

### Run a command in a container

In a container, run each command as a one-off container of the same image, against the same databases:

```shell
docker run --rm -it --env-file servicecontrol.env ghcr.io/particular/servicecontrol:<version> --start-data-migration
```

The RavenDB source must be an external server.
