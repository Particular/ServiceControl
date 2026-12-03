# Migration Engine: Instructions

> [!NOTE]
> Production copying remains blocked until the complete migration ships. `--migration-source-report` works; `--start-data-migration` reports that copying is unavailable.

This page tells you how to move the data of a ServiceControl error instance from RavenDB to SQL Server or PostgreSQL. The ServiceControl executable provides the offline command and the online copier, so you do not need a separate tool. [The migration overview](ravendb-to-sql-migration-overview.md) explains how the migration works and why.

The migration does not move the audit instance or the monitoring instance. The audit instance has no migration path and the monitoring instance keeps its data in memory, so it has nothing to move.

## How the migration runs

Run `--start-data-migration` with ServiceControl stopped to copy the data it needs to open, including every failed message RavenDB last modified at or after one hour before its newest unresolved message's last-modified time. There is no upper bound. **This part is your outage**. After the command succeeds, start ServiceControl to copy the unresolved failed messages, the group comments, the event log and the archived and resolved failed messages in the background. **The migration never writes to RavenDB**.

> [!IMPORTANT]
> Until ServiceControl opens, you can go back to RavenDB and lose nothing. After it opens, you cannot go back.

The migration copies the data in categories, and each category is Copying, Done, Failed or Abandoned. [The overview](ravendb-to-sql-migration-overview.md#when-something-goes-wrong-you-decide-what-happens-next) explains the categories and the states.

The steps below follow this path:

```mermaid
flowchart TD
    subgraph prepare["ServiceControl runs on RavenDB"]
        S1["1. Upgrade and run --migration-source-report"]
        S2["2. Create an empty SQL database and run --setup"]
        S3["3. Choose the optional data windows"]
        S4["4. Run --migration-dry-run and book the outage"]
        S1 --> S2 --> S3 --> S4
    end

    subgraph outage["ServiceControl stopped: the outage"]
        S6["5. Stop ServiceControl and every ingestion worker, then run --start-data-migration"]
        Q1{"Did --start-data-migration succeed?"}
        Fix["Correct the reported cause"]
        RetryAbandon1["Run --migration-retry or --migration-abandon for the Failed category"]
        Back["Go back: set StorageType to RavenDB and start ServiceControl"]
        S6 --> Q1
        Q1 -->|"No: a check failed or the command stopped"| Fix --> S6
        Q1 -->|"No: a required category is Failed"| RetryAbandon1 --> S6
        Q1 -.->|"Give up, nothing is lost"| Back
    end

    subgraph online["ServiceControl open on SQL: no way back to RavenDB"]
        S7["6. Start ServiceControl"]
        S8["7. Watch the background copy with --migration-status"]
        Q2{"Is an optional category Failed?"}
        RetryAbandon2["Stop ServiceControl, run --migration-retry or --migration-abandon, then start it"]
        S9["8. Stop ServiceControl, run --migration-verify, then start it"]
        S7 --> S8 --> Q2
        Q2 -->|Yes| RetryAbandon2 --> S8
        Q2 -->|"No: every category is Done or Abandoned"| S9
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

- Let retries finish where you can. ServiceControl stays closed until every retry-issued message, every message that holds a retry claim and every failed message of any status that RavenDB last modified at or after one hour before the newest unresolved message's last-modified time is copied. A retry-issued message never ages out. There is no upper bound on the recent set. A retry, archive or resolve after the newest unresolved message's last-modified time counts too and can lengthen the outage. Older unresolved messages without a claim copy after ServiceControl opens, so a large unresolved backlog does not lengthen the outage, but it does lengthen the background copy. The cutoff is the newest unresolved message's last-modified time minus one hour. It stays the same across restarts and retries unless RavenDB expiration removes that message. Expiration can move the cutoff earlier or leave no unresolved message. With no unresolved message only the retry-issued messages and claim holders copy. Archived and resolved messages outside the recent set that hold no claim copy only after ServiceControl opens. The exception is a RavenDB index that is broken or leaves out some failed messages: then the copy reads every failed message during the outage, logs a warning, and a large archive makes the outage longer too.
- Run `--import-failed-errors` while the instance is still on RavenDB. A failed error import is a message that ServiceControl took off the error queue but failed to store. The migration copies these either way, but imported ones arrive as ordinary failed messages.
- Let retry, archive and unarchive operations finish on RavenDB before stopping ServiceControl. The offline command refuses persisted batches, the retry forwarding marker, and archive or unarchive operation documents. Stopping ServiceControl leaves unfinished work persisted.

Keep these settings as they are:

- Keep `ServiceControl/RetryHistoryDepth` above 0. If it is 0 or less, the migration refuses to start. At that value, the first completed retry after the move deletes all the copied retry history.
- Do not change `ServiceControl/ErrorRetentionPeriod` or `ServiceControl/EventRetentionPeriod` until the migration is finished. The migration uses them to decide which rows are too old to copy. If one changes after an optional category has started copying with its default window, ServiceControl refuses to start and names the category.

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

## Step 1: Upgrade ServiceControl and make the source report

> [!IMPORTANT]
>
> - Upgrade the instance to the latest version in the usual way, and keep it on RavenDB. The version that copies the data must be the version that last ran against RavenDB. Start it once on RavenDB, without `MigrationMode`, and let it finish starting. A startup check refuses the copy until it has.
> - Do not start ServiceControl again until step 6. If ServiceControl starts on the new database before `--start-data-migration`, it writes rows to the database, and the migration then refuses that database. If this happens, start again from a new, empty database.

Then make the source report. The report shows what ServiceControl can read from RavenDB, so you find a wrong setting early. Start the instance executable with the `--migration-source-report` argument:

```powershell
# Windows installation. Start this from the installation folder of the instance.
.\ServiceControl.exe --migration-source-report
```

```shell
# Container, against an external RavenDB server.
docker run --rm --env-file servicecontrol.env ghcr.io/particular/servicecontrol:<version> --migration-source-report
```

Where you run the report depends on the source:

- External server: run the report while ServiceControl runs. The report only reads.
- Embedded database: stop the ServiceControl service first. Run the report, then start the service again. The report starts its own RavenDB process on the data directory, and it cannot do that while the instance holds the directory.

The report prints:

- The source persistence that it read.
- The RavenDB server version.
- Whether the source is embedded or external, and where it is.
- The name of each of the two databases, and the setting that each name came from.
- A row count for every collection in both databases.

The report exits with 0 when it prints a report, and with 1 when it cannot. If the report fails, read [Errors from the RavenDB source](#errors-from-the-ravendb-source).

## Step 2: Create an empty SQL database

1. Create a new database on SQL Server or PostgreSQL.
2. In the configuration of the instance, set `ServiceControl/StorageType` to `SQLServer` or `PostgreSQL`.
3. Set `ServiceControl/Database/ConnectionString` to the new database.
4. Set `ServiceControl/MessageBody/StorageType` to `FileSystem`, `AzureBlob` or `S3`, and set the settings for that storage type.
5. Run `ServiceControl.exe --setup`. This creates the SQL schema, which includes the table where the migration saves its progress.

## Step 3: Choose the optional data

If you want less optional data, set a shorter window for the optional categories. A window is how far back an optional category copies. Set it to `0` to turn the category off. The SQL checkpoints record the migration.

| Setting | Default | What it does |
| --- | --- | --- |
| `ServiceControl/Migration/EventLogWindow` | The value of `ServiceControl/EventRetentionPeriod` | How far back the event log copy goes. |
| `ServiceControl/Migration/ArchivedAndResolvedFailedMessagesWindow` | The value of `ServiceControl/ErrorRetentionPeriod` | How far back the copy of archived and resolved messages goes. |

By default, the migration copies all the optional data that RavenDB still holds (current retension period setting). A window longer than the retention period copies nothing extra. After a category starts copying, you cannot change its window. To stop it early, abandon it.

The unresolved failed messages and the group comments have no window and no setting turns them off. They copy once ServiceControl opens, however old the unresolved messages are. The recent errors copy during the outage and have no window setting either. This set includes every failed message last modified at or after one hour before the newest unresolved message's last-modified time, with no upper bound. With no unresolved message, the recent set is empty. A `MessageFailed` event that was waiting when you stopped ServiceControl is sent only if its message is in that set, is retry-issued or holds a retry claim, so give the old instance time to send its pending events before the outage. Group comments appear in ServicePulse as their batches commit, after the unresolved failed messages category is Done or Abandoned.

## Step 4: Run the dry run

The dry run reads RavenDB and tells you what the migration will do, including an estimate of how long ServiceControl will be closed. It does not write anything. Run it with the `--migration-dry-run` argument, in the same way as the source report. [The overview](ravendb-to-sql-migration-overview.md#the-dry-run) lists what it reports.

Book the outage from the estimate in the report, and add a margin. It is an estimate, not a promise. If the report says that a required category will end Failed and that a retry cannot fix it, plan to abandon that category after it fails.

## Step 5: Run the offline command

1. Stop ServiceControl and every ingestion worker.
2. Run `ServiceControl.exe --start-data-migration` from the instance installation folder. In a container deployment, run the command in a one-off container against the same databases.
3. Wait for the command to finish. It runs the startup checks, copies every required category, and saves progress in SQL. It never starts the API, ingestion, or other hosted services.
4. If the command fails, correct the reported cause. Run `--start-data-migration` again to resume. A Failed category still needs retry or abandon first.

The command exits without starting ServiceControl.

## Step 6: Start ServiceControl

After the offline command reports success, start the ServiceControl service or container. ServiceControl detects the migration from SQL checkpoints and copies optional categories in the background.

Normal startup refuses an unfinished required copy and tells you to run `--start-data-migration`; it never resumes that copy itself.

> [!IMPORTANT]
> Do not start any `--error-ingestion-only` worker until the offline command succeeds and the main ServiceControl instance opens. A worker cannot detect a migration before its first checkpoint exists.

If something goes wrong, read [If something goes wrong](#if-something-goes-wrong).

## Step 7: Watch the background copy

ServiceControl is open and works as usual while the optional categories copy. You can see the progress in three places:

- The ServicePulse activity feed. It shows when a category fails and when RavenDB cannot be reached.
- The ServiceControl log.
- The output of `--migration-status`. This command does not open RavenDB, so you can run it at any time.

If the copy slows down your production work, raise `ServiceControl/Migration/ThrottlePauseMilliseconds` and restart. This is the pause between two background batches. The default is 100 milliseconds.

> [!IMPORTANT]
> To give up an optional category, use [the abandon command](#to-abandon-a-category).

Keep RavenDB running until every category is Done or Abandoned. If RavenDB goes down after ServiceControl opens, ServiceControl keeps running. The optional categories wait for RavenDB to come back, or you can abandon them.

## Step 8: Finish the migration

1. Stop ServiceControl.
2. Run `--migration-verify`. It counts the rows in RavenDB again, and compares them with the rows that the copy read. It also shows the skipped rows. Merged and changed rows are not shown here. Each one is logged as a warning by the copy run that merged or changed it, and that run's summary counts them. It exits with 0 only when every category is Done or Abandoned.
3. Start ServiceControl. Finished checkpoints remain in SQL, but no background copy runs and RavenDB is not opened.

Verify reads all the data in RavenDB again, but not the message bodies. On a large instance this takes time, and ServiceControl is stopped during that time.

If verify shows rows that the copy did not read, keep RavenDB. Those rows are only in RavenDB. RavenDB can show fewer rows than the copy read when nothing is wrong, because RavenDB deletes old rows. [The overview](ravendb-to-sql-migration-overview.md#the-dry-run) explains why.

No configuration change is needed to finish. Once every category is Done or Abandoned, subsequent starts leave RavenDB unopened.

## If something goes wrong

### A startup check fails

ServiceControl does not start, and its log names the check that failed. Nothing is copied. Correct the cause, then run `--start-data-migration` again. The dry run runs the same checks, so you can use it to test your correction.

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

A category becomes Failed when it cannot copy rows, or when an error stops it. The rows that it already copied stay in SQL. A restart does not change a Failed category. You must run one of two commands.

#### To retry a category

1. Stop ServiceControl.
2. Read why the category failed. The reason is in the startup refusal and in the output of `--migration-status`.
3. Correct the cause. It is usually outside the migration, for example the body storage cannot be reached, a certificate expired, a database is down, or a disk is full.
4. Run `--migration-retry <category>` to reset the migration progress for that category.
5. For a required category, run `--start-data-migration` again before starting ServiceControl. For an optional category, start ServiceControl. The category copies again from the start.

#### To abandon a category

1. Stop ServiceControl.
2. Run `--migration-abandon <category>`. When you abandon a category, the categories that depend on it are abandoned too.
3. If any required category remains unfinished, run `--start-data-migration` again. Otherwise, start ServiceControl.

> [!IMPORTANT]
> **Abandon is final**. The rows that the category already copied stay in SQL, and the rest are not copied. Abandon a category when a retry cannot fix it, or when the data is not worth the time. You cannot retry the event log, so you can only abandon it.

You can abandon a required category only after it starts copying. You can abandon an optional category at any time, for example to stop a large copy early.

### You want to go back to RavenDB

You can go back to RavenDB without losing data only while ServiceControl is still closed:

1. Set `ServiceControl/StorageType` back to RavenDB.
2. Start ServiceControl.

You lose only the copy. To try the migration again later, start from step 2 with a new, empty SQL database.

> [!IMPORTANT]
> Do not use the old copy again. The migration skips the categories that it finished, and misses everything that RavenDB received after that.

After ServiceControl opens on SQL, you cannot go back. You can only finish the migration, or abandon what is left.

### Errors from the RavenDB source

The source report, the dry run and the migration show these errors when they cannot read RavenDB:

- `has no database named ...`: the database name in the setting that the message names is wrong. Correct that setting.
- `refused its client certificate access ...`: give that certificate Read access to the database, or use a certificate that already has this access.
- `is secured but no client certificate is configured`: the connection string starts with `https://`. Set `ServiceControl/RavenDB/ClientCertificatePath` or `ServiceControl/RavenDB/ClientCertificateBase64`.
- `is valid from ... to ..., which does not include now`: the client certificate expired, or it is not valid yet. Use a current certificate.
- `has no version recorded` or `was last run by version ...`: the RavenDB source was not last run by this version of ServiceControl. Start this version on RavenDB without `MigrationMode`, let it finish starting, stop it, and run `--start-data-migration` again.
- `ServiceControl expects RavenDB Server version ... or higher`: the external RavenDB server is older than this version of ServiceControl supports. Upgrade the RavenDB server.
- `could not start a server for the embedded database ...`: the rest of the line gives the reason. Usually a ServiceControl instance still holds the data directory. Stop that instance and try again. The other reasons are a port that is already in use, and a missing RavenDB server.
- `did not finish loading within 5 minutes`: another process holds the embedded data directory, or the directory is damaged. You cannot change the 5 minutes.

## Commands and settings

On an embedded source, stop ServiceControl before you run a command that opens RavenDB. **Only one RavenDB process can use the data directory**. The overview lists [every command and when it can run](ravendb-to-sql-migration-overview.md#the-dry-run), [the retry and abandon commands](ravendb-to-sql-migration-overview.md#retry-and-abandon), and [every migration setting](ravendb-to-sql-migration-overview.md#monitoring-and-settings).

### Run a command in a container

In a container, run each command as a one-off container of the same image, against the same databases:

```shell
docker run --rm -it --env-file servicecontrol.env ghcr.io/particular/servicecontrol:<version> --start-data-migration
```

The RavenDB source must be an external server.
