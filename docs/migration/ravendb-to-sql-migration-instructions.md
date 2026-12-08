# Migration Engine: Instructions

> [!NOTE]
> Production copying remains blocked until the complete migration ships. `--start-data-migration` reports that copying is unavailable, and `--migration-status` refuses with the same message.

This page tells you how to move the data of a ServiceControl error instance from RavenDB to SQL Server or PostgreSQL. The ServiceControl executable provides the offline command and the online copier, so you do not need a separate tool. [The migration overview](ravendb-to-sql-migration-overview.md) explains how the migration works and why.

The migration does not move the audit instance or the monitoring instance. The audit instance has no migration path and the monitoring instance keeps its data in memory, so it has nothing to move.

## How the migration runs

Run `--start-data-migration` with ServiceControl stopped to copy the data it needs to open, including every failed message RavenDB last modified at or after one hour before its newest unresolved message's last-modified time. There is no upper bound. **This part is your outage**. After the command succeeds, start ServiceControl. It starts every optional category by itself, and they copy in the background. From ServicePulse you can pause, resume, retry or abandon each optional category, change how far back a windowed one copies, or cancel the whole background copy. **The migration never writes to RavenDB**.

> [!IMPORTANT]
> Until ServiceControl opens, you can go back to RavenDB and lose nothing. After it opens, you cannot go back.

The migration copies the data in categories, and each category is Copying, Done, Failed or Abandoned. An optional category can also be Paused. ServicePulse and `GET /api/migration` show an optional category that the copier has not reached as Waiting instead of Copying, and a category that must follow another is Waiting until the other is finished. Waiting is not an error. [The overview](ravendb-to-sql-migration-overview.md#when-something-goes-wrong-you-decide-what-happens-next) explains the categories and the states.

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

Make sure that your setup is supported:

- The RavenDB source is one of these:
  - embedded on the host (Windows installation only)
  - self-hosted on your network, or RavenDB Cloud
- The primary database and the throughput database of RavenDB are on the same server or cluster.
- The SQL target is SQL Server or PostgreSQL.
- A SQL Server target has Full-Text Search installed. Message search needs it, so `--setup` fails without it. The stock SQL Server container image does not have it. PostgreSQL needs nothing extra.
- The ServiceControl host can connect to RavenDB, to the SQL database, and to the message body storage at the same time.
- If ServiceControl runs in a container, RavenDB is an external server. The container image does not contain the RavenDB server, so it cannot open an embedded database.

Get the data ready:

- Let retries finish where you can. The outage copies these failed messages, however many there are:
  - every retry-issued message, whatever its age
  - every message that holds a retry claim, whatever its age
  - every message, in any status, that changed less than an hour before the newest unresolved message changed, or after it

  A retry, archive or resolve after the newest failure lands in that set too, so it makes the outage longer. Other older messages copy after ServiceControl opens, in the background. The overview explains [how the cutoff is found](ravendb-to-sql-migration-overview.md#recent-errors), and the one case where a large archive makes the outage longer.
- Run `--import-failed-errors` while the instance is still on RavenDB. These are messages that ServiceControl took off the error queue but could not store. The migration copies them either way, but imported ones arrive as ordinary failed messages.
- Let retry, archive and unarchive operations finish on RavenDB before you stop ServiceControl. The offline command refuses to copy while any of this work is unfinished, and stopping ServiceControl does not finish it.
- Turn off document expiration on the primary RavenDB database. This is not mandatory, but is recommended, because it gives a steadier copy. The migration never changes RavenDB, so expiration keeps deleting old messages and event log items during the copy. That can skip a message, or stop a category until you retry it. A normal start on RavenDB turns expiration back on, so do this after ServiceControl last runs on RavenDB, which is after step 3 if you run it:
  1. Stop ServiceControl.
  2. For an embedded database, start ServiceControl with `--maint`, with `ServiceControl/StorageType` still set to RavenDB. Maintenance mode runs RavenDB so that Studio can reach it, and it does not turn expiration back on.
  3. In RavenDB Studio, [turn off document expiration](https://docs.ravendb.net/6.2/studio/database/settings/document-expiration) for the primary database. This is not mandatory, but is recommended, because it gives a steadier copy
  4. [Backup RavenDB](https://docs.particular.net/servicecontrol/storage/ravendb/backup-sc-database).
  5. Stop maintenance mode.

  If you go back to RavenDB later, the next normal start turns expiration on again.

Keep these settings as they are:

- Keep `ServiceControl/RetryHistoryDepth` above 0. If it is 0 or less, the migration refuses to start. At that value, the first completed retry after the move deletes all the copied retry history.
- Do not change `ServiceControl/ErrorRetentionPeriod` or `ServiceControl/EventRetentionPeriod` until the migration is finished. The migration uses them to decide which rows are too old to copy. A change does not move the date that a started category copies from, but it changes how long SQL keeps the rows, so SQL can delete copied rows soon after the copy writes them.

## Keep the RavenDB settings

The migration reads RavenDB through the RavenDB settings that the instance already has. You do not add new settings for the source. Keep these settings in the configuration of the instance, also after you change `ServiceControl/StorageType` to SQL Server or PostgreSQL.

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
> - Start the upgraded instance on RavenDB once, and let RavenDB finish indexing. The background copy walks RavenDB indexes that the new version defines, and the migration cannot create them, because it only reads RavenDB. Nothing checks this before ServiceControl opens on SQL, and after that the only remedy for a missing index is to abandon the category.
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

Use the row counts of the required categories to plan the outage. The recent errors copy during the outage and have no window setting. This set includes every failed message last modified at or after one hour before the newest unresolved message's last-modified time, with no upper bound. With no unresolved message, the recent set is empty. A `MessageFailed` event that was waiting when you stopped ServiceControl is sent only if its message is in that set, is retry-issued or holds a retry claim, so give the old instance time to send its pending events before the outage.

## Step 4: Run the offline command

1. Stop ServiceControl and every ingestion worker.
2. Run `ServiceControl.exe --start-data-migration` from the instance installation folder. In a container deployment, run the command in a [one-off container](#run-a-command-in-a-container) against the same databases.
3. Answer its questions. The command numbers its steps, and shows only the steps that apply to this run:
   - First it asks you to confirm that ServiceControl and every ingestion worker are stopped.
   - **Configuration**: it shows every value the migration uses and where each came from, with passwords masked, and asks "Is this correct?".
   - **Checks**: it runs the startup checks and shows `[ok]`, `[FAIL]` or `[skip]` for each. The first `[FAIL]` stops the run.
   - **Rows to copy**: it counts the rows of each required category that is not finished.
   - **Start the copy**: it asks "Start the copy?". Nothing is copied before you answer yes.
   - **Copying required data**: it copies each required category and shows its progress. When the copy ends, it lists the skipped rows: each row skipped as a fault with its id and reason, and the harmless skips as a count. The log file of the run also has a warning for every skipped row, harmless skips included, with its id, reason and detail, unless the log level is above Warning. In a container the log goes to the console, so keep the console output.
   - **Failed categories**: if a required category is Failed, it asks you to retry it, abandon it or stop, see [A category is Failed](#a-category-is-failed).
   - **Verify**: it counts the RavenDB rows again and compares them with the rows the copy read. This reads every required category once more, so it adds to the outage. It judges only the required categories. The command sets nothing for the optional categories, and ServicePulse shows them.
4. If the command fails or you stop it, correct the reported cause. Run `--start-data-migration` again to resume. The next run continues from where the migration is, and skips the steps that no longer apply.

The command exits without starting ServiceControl. It exits with 0 when the required data is copied and verify is clean. Then start ServiceControl. It exits with 1 when you answer no or stop, a check fails, a category is Failed, or the run is cancelled. It exits with 2 when nothing is outstanding but verify found rows that the copy did not read.

Outside a container, the command logs to its own file for each run, named `migration-<yyyy-MM-dd-HHmmss>.txt`, in the log folder of the instance next to `logfile.txt`. In a container, the log goes to the console.

## Step 5: Start ServiceControl

After the offline command exits with 0, start the ServiceControl service or container. ServiceControl detects the migration from SQL checkpoints. It starts every optional category it can copy, and copies them in the background.

Normal startup refuses an unfinished required copy and tells you to run `--start-data-migration`; it never resumes that copy itself.

> [!IMPORTANT]
> Do not start any `--error-ingestion-only` worker until the offline command succeeds and the main ServiceControl instance opens. A worker cannot detect a migration before its first checkpoint exists.

If something goes wrong, read [If something goes wrong](#if-something-goes-wrong).

## Step 6: Copy the optional data in ServicePulse

When ServiceControl opens, it starts every optional category that has not been started or abandoned, as a start in ServicePulse with no date does. A started category copies in the background, and carries on after a restart. A restart starts no category twice, and never starts one you abandoned.

The unresolved failed messages and the group comments have no window, so every unresolved message is copied however old it is. Group comments copy only after the unresolved failed messages category is Done or Abandoned, and appear in ServicePulse as they copy. ServicePulse shows a percentage for a category once ServiceControl has an estimate of its rows from RavenDB. When RavenDB cannot give one cheaply, for example because an index is not up to date, the category shows its counts without a percentage.

The other two optional categories, the event log and the archived and resolved failed messages, have a date to copy from. ServiceControl starts each one from one retention period ago, so everything RavenDB still holds is copied. You can move the date afterwards, see [To change how far back a category copies](#to-change-how-far-back-a-category-copies). ServicePulse offers no earlier date, because SQL deletes older rows soon after they are copied. If you do not want a category, abandon it in ServicePulse. It keeps any rows it copied before you did.

ServiceControl is open and works as usual while the optional categories copy. You can see the progress in four places:

- The Data migration page in ServicePulse. It shows the phase of the background copy, each category with its state, counts and last error, and the actions you can take. The Dashboard shows a banner while the copy is outstanding.
- The Events page in ServicePulse, which shows the ServiceControl event log. It lists every action taken on the background copy, when a category fails and when RavenDB cannot be reached.
- The ServiceControl log.
- The output of `--migration-status`, or `GET /api/migration`. Neither opens RavenDB, so you can use them at any time.

From the Data migration page, an administrator can:

- Start an optional category that has no row. ServiceControl starts every category it can copy when it opens, so this applies only to a category it could not start then.
- Pause a category. It stops at the next batch, and the other categories carry on. The pause survives a restart of ServiceControl. If document expiration is still on in RavenDB, RavenDB keeps deleting data older than its retention while a category is paused, so do not pause for longer than you must.
- Resume a paused category. It carries on from where it stopped. Resume also starts a category again that stopped on an error, for example because RavenDB could not be reached.
- Retry a Failed category. It copies the category again from the start. The event log cannot be retried.
- Abandon a category. The rows it copied stay in SQL, and the rest are not copied. This is final.
- Cancel the background copy. Every optional category that is not Done becomes Abandoned, including any you never started, and the migration is finished. This is final, and ServiceControl stays on SQL.

These actions need no restart and no one-off container. ServicePulse shows the buttons only to users who may take the action, and only for the actions the category accepts at that moment.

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

A later date stops the copy of that category sooner. The rows it already copied stay in SQL, including any from before the new date. An earlier date continues the copy from where it reached, back to the new date, and a Done category goes back to Copying. Nothing is copied twice. If the copy is running, it stops and starts again with the new date. If the category is paused, the date applies when you resume it.

A Failed category takes a new date only when it can be retried, and the date applies after the retry. The event log cannot be retried, so a Failed event log keeps its date. An Abandoned category keeps its date too.

If the copy slows down your production work, pause the category in ServicePulse and resume it later. Abandon it only if you no longer want its data.

> [!IMPORTANT]
> Retry or abandon a Failed optional category in ServicePulse. No command does it. Until you do, it stays Failed, and `--migration-status` shows it.

> [!IMPORTANT]
> Finish or cancel the background copy before you upgrade ServiceControl. Nothing checks that the version that resumes a paused category is the version that last ran against RavenDB.

SQL retention deletes nothing until every category is Done or Abandoned, including while a category is Failed or Paused or has not started, so the SQL database grows past the retention period during that time. Retention resumes at the next hourly check after the last category finishes. The purge API answers `400` with status `error` and names the unfinished categories. If a category stays unfinished for a long time, resume, retry or abandon it in ServicePulse, or cancel the background copy.

Keep RavenDB running until every category is Done or Abandoned. If RavenDB goes down after ServiceControl opens, ServiceControl keeps running. The optional categories wait for RavenDB to come back, or you can abandon them or cancel the copy.

## Step 7: Finish the migration

The migration is finished when every category is Done or Abandoned. ServicePulse and `--migration-status` show it. Finished checkpoints remain in SQL, but no background copy runs and RavenDB is not opened.

An administrator can acknowledge the finished migration from the Data migration page, or with `POST /api/migration/acknowledge`. The Data migration page then reports no migration, and the checkpoints stay, so `--migration-status` still shows them. Acknowledge is available only when the migration is finished.

To check the required data again, stop ServiceControl and run `--start-data-migration`. Every required category is Done or Abandoned, so it shows the configuration, runs the checks and verifies. Then start ServiceControl.

Verify checks the required categories only. It counts the rows in RavenDB again, and compares them with the rows that the copy read. It also shows the skipped rows by reason, and the rows that each abandoned category did not read.

Merged and changed rows are not shown here. Each one is logged as a warning by the copy run that merged or changed it, and that run's summary counts them.

Verify sets the exit code:

- 1 while a required category is Failed or still copying, and when the run cannot read the checkpoints.
- 2 when nothing is outstanding but rows were not read, so read the report before you remove RavenDB. It is also 2 when the run cannot open RavenDB, and then it does not verify.
- 0 otherwise. Skipped and abandoned rows are listed but do not change the exit code.

Verify reads all the data in RavenDB again, but not the message bodies. On a large instance this takes time, and ServiceControl is stopped during that time.

If verify shows rows that the copy did not read, keep RavenDB. Those rows are only in RavenDB. RavenDB can show fewer rows than the copy read when nothing is wrong, because RavenDB deletes old rows. [The overview](ravendb-to-sql-migration-overview.md#the-offline-command) explains why.

No configuration change is needed to finish. Once every category is Done or Abandoned, subsequent starts leave RavenDB unopened.

## If something goes wrong

### A startup check fails

The offline command shows `[FAIL]` next to the check, prints why it failed, and stops. Nothing is copied. Correct the cause, then run `--start-data-migration` again. Before the copy has started, you can test your correction and answer no at "Start the copy?".

### RavenDB holds unfinished operations

The offline command makes this refusal before it copies anything. The refusal names the unfinished operation families and an example document id from each. The migration does not copy active operation state. Completed retry history and outstanding retry claims do not cause this refusal.

1. Set `ServiceControl/StorageType` back to RavenDB.
2. Start ServiceControl.
3. Let retry batches resume when ServiceControl starts. An archive or unarchive operation resumes only when you request the same group action again. If that is no longer possible, for example because no failed messages remain in the group, contact Particular support. Do not delete the leftover documents yourself.
4. Wait until the retry, archive and unarchive operations finish.
5. Stop ServiceControl.
6. Set `ServiceControl/StorageType` back to the SQL target.
7. Run `--start-data-migration` again.

If the refusal persists, contact support rather than deleting operation documents. A batch document can remain without its operation document.

### A category is Failed

A category becomes Failed when it cannot copy rows, or when an error stops it. The rows that it already copied stay in SQL. A restart does not change a Failed category.

When a required category is Failed, the offline command shows it with its reason and asks you to choose:

- `r`: retry it now. The run copies the category again from the start.
- `a`: abandon it.
- `s`: stop. The run exits with 1. When you run `--start-data-migration` again, it comes back to this choice.

Without a console, pass `--retry=<category>` or `--abandon=<category>`. If neither names the Failed category, the run stops with exit code 1. Each `--retry` is used once per run, so a category that fails again stops the run.

These choices cover the required categories only. Retry or abandon an optional category in ServicePulse.

#### To retry a category

1. Read why the category failed. The run shows the reason with the skip reasons, and lists the rows it skipped as faults when the copy ends. `--migration-status` shows the skip count and any error, but not the skip reasons.
2. Correct the cause. It is usually outside the migration, for example the body storage cannot be reached, a certificate expired, a database is down, or a disk is full.
3. Answer `r`. You can also stop, correct the cause, and run `--start-data-migration` again.

An optional category that an error left copying is not Failed and needs no retry. It resumes by itself on the next start.

#### To abandon a category

1. Answer `a`.
2. Read the warning. When you abandon a category, the categories that depend on it are abandoned too, and the warning names them.
3. Type `ABANDON` to confirm. With `--abandon=<category>`, the run does not ask.

> [!IMPORTANT]
> **Abandon is final**. The rows that the category already copied stay in SQL, and the rest are not copied. Abandon a category when a retry cannot fix it, or when the data is not worth the time.

Abandon a required category only after a copy has failed and a retry did not help. Until ServiceControl first opens on SQL, going back to RavenDB loses nothing.

You can abandon an optional category at any time, for example to stop a large copy early. To give up every optional category that is not Done at once, cancel the background copy from ServicePulse instead.

### A background category stops with an index error

The Data migration page shows one of these errors on the event log or the archived and resolved failed messages, and the category stops until you resume it:

- `The RavenDB index ... is missing or was deployed by another version of ServiceControl`: RavenDB does not hold the index this version walks, or holds an older definition of it. This happens when this version was not started on RavenDB before the migration, as [step 1](#step-1-upgrade-servicecontrol) asks. Do not start ServiceControl on RavenDB to fix it, because ServiceControl has already written new data to SQL. Abandon the category.
- `The RavenDB index ... holds ... of the ... documents in ...`: RavenDB could not index some documents, so the copy would leave them out. RavenDB Studio lists the documents it could not index. Fix them in RavenDB and resume the category, or abandon it.

### RavenDB cannot be reached after ServiceControl opened

ServiceControl keeps running. The background copy stops, and the Data migration page in ServicePulse shows the error on the category. When RavenDB is back, resume the category from ServicePulse. If RavenDB is not coming back, abandon the categories that are left, or cancel the copy.

### You want to go back to RavenDB

You can go back to RavenDB without losing data only while ServiceControl is still closed:

1. Set `ServiceControl/StorageType` back to RavenDB.
2. Start ServiceControl.

You lose only the copy. To try the migration again later, start from step 2 with a new, empty SQL database.

> [!IMPORTANT]
> Do not use the old copy again. The migration skips the categories that it finished, and misses everything that RavenDB received after that.

After ServiceControl opens on SQL, you cannot go back. You can only finish the migration.

### RavenDB is gone

If RavenDB is lost while a required category is unfinished, you must restore RavenDB to finish the migration. Until then, the offline command stops at the check "the migration source opens". After ServiceControl opens, the optional categories wait for RavenDB, so you must restore it to finish them too.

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

The migration has two commands. `--start-data-migration` runs the offline part, and `--migration-status` shows each category's state. On an embedded source, stop ServiceControl before you run `--start-data-migration`. **Only one RavenDB process can use the data directory**. The overview lists [the commands and when they can run](ravendb-to-sql-migration-overview.md#the-offline-command), [retry and abandon](ravendb-to-sql-migration-overview.md#retry-and-abandon), and [every migration setting](ravendb-to-sql-migration-overview.md#monitoring-and-settings).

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
