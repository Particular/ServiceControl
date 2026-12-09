namespace ServiceControl.Migration;

/// <summary>
/// What the background copier is doing in this process. Stopped means this start's run ended on an error and
/// does not run again before a resume or a restart.
/// </summary>
enum MigrationCopierRunState
{
    Idle,
    Running,
    Stopping,
    Stopped
}
