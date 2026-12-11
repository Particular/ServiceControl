namespace Particular.ServiceControl.Hosting
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Reflection;
    using global::ServiceControl.Configuration;
    using global::ServiceControl.Hosting.Commands;
    using ServiceBus.Management.Infrastructure.Settings;

    class HostArguments
    {
        public HostArguments(string[] args)
        {
            if (SettingsReader.Read<bool>(Settings.SettingsRootNamespace, "MaintenanceMode"))
            {
                args = [.. args, "-m"];
            }

            var defaultOptions = new OptionSet
            {
                { "?|h|help", "Help about the command line options.", key => Help = true }
            };

            var maintenanceOptions = new OptionSet
            {
                {
                    "m|maint|maintenance",
                    "Run RavenDB only - use for DB maintenance",
                    s => Command = typeof(MaintenanceModeCommand)
                }
            };

            var externalInstallerOptions = new OptionSet
            {
                {
                    "s|setup",
                    "Internal use - for new installer",
                    s => Command = typeof(SetupCommand)
                },
                {
                    "skip-queue-creation",
                    "Skip queue creation during install/update",
                    s => SkipQueueCreation = true
                }
            };

            var reimportFailedErrorsOptions = new OptionSet
            {
                {
                    "import-failed-errors",
                    "Import failed error messages",
                    s => Command = typeof(ImportFailedErrorsCommand)
                }
            };

            var errorIngestionOnlyOptions = new OptionSet
            {
                {
                    "error-ingestion-only",
                    "Run only error ingestion, for scaling out ingestion across several processes",
                    s => ErrorIngestionOnly = true
                }
            };

            var timeoutManagementOnlyOptions = new OptionSet
            {
                {
                    "timeout-management-only",
                    "Run only timeout management: its queue ingestion, API and background jobs",
                    s => TimeoutManagementOnly = true
                }
            };

            var abandon = new List<string>();
            var retry = new List<string>();
            Abandon = abandon;
            Retry = retry;

            var migrationOptions = new OptionSet
            {
                {
                    "start-data-migration",
                    "Copy required migration data with ServiceControl stopped",
                    s => Command = typeof(MigrateCommand)
                },
                {
                    "non-interactive",
                    "Answer every migration prompt yes, and take every other answer from the arguments",
                    s => NonInteractive = true
                },
                {
                    "abandon=",
                    "Abandon what a required migration category has not copied, repeatable",
                    s => abandon.Add(s)
                },
                {
                    "retry=",
                    "Copy a Failed required migration category again, repeatable",
                    s => retry.Add(s)
                }
            };

            var migrationStatusOptions = new OptionSet
            {
                {
                    "migration-status",
                    "Report the state of a migration, category by category",
                    s => Command = typeof(MigrationStatusCommand)
                }
            };

            try
            {
                // Parsed before setup returns, so setup can refuse to provision an ingestion-only worker.
                errorIngestionOnlyOptions.Parse(args);
                timeoutManagementOnlyOptions.Parse(args);

                if (ErrorIngestionOnly && TimeoutManagementOnly)
                {
                    throw new Exception("--error-ingestion-only and --timeout-management-only cannot be combined. Start one process for each.");
                }

                externalInstallerOptions.Parse(args);

                if (Command == typeof(SetupCommand))
                {
                    return;
                }

                maintenanceOptions.Parse(args);

                if (Command == typeof(MaintenanceModeCommand))
                {
                    return;
                }

                reimportFailedErrorsOptions.Parse(args);

                if (Command == typeof(ImportFailedErrorsCommand))
                {
                    return;
                }

                migrationOptions.Parse(args);

                if (Command == typeof(MigrateCommand))
                {
                    if (ErrorIngestionOnly || TimeoutManagementOnly)
                    {
                        throw new Exception("--start-data-migration cannot run with --error-ingestion-only or --timeout-management-only. Stop every instance before running the offline migration.");
                    }
                    return;
                }

                migrationStatusOptions.Parse(args);

                if (Command == typeof(MigrationStatusCommand))
                {
                    return;
                }

                if (ErrorIngestionOnly)
                {
                    Command = typeof(ErrorIngestionOnlyCommand);
                    return;
                }

                if (TimeoutManagementOnly)
                {
                    Command = typeof(TimeoutManagementOnlyCommand);
                    return;
                }

                defaultOptions.Parse(args);
            }
            catch (Exception e)
            {
                Console.WriteLine(e.Message);
                Help = true;
            }
        }

        public Type Command { get; private set; } = typeof(RunCommand);

        public bool Help { get; private set; }

        public bool SkipQueueCreation { get; private set; }

        public bool ErrorIngestionOnly { get; private set; }

        public bool TimeoutManagementOnly { get; private set; }

        public bool NonInteractive { get; private set; }

        public IReadOnlyList<string> Abandon { get; private set; }

        public IReadOnlyList<string> Retry { get; private set; }

        public void PrintUsage()
        {
            var helpText = string.Empty;

            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("ServiceControl.Hosting.Help.txt");

            if (stream != null)
            {
                using var streamReader = new StreamReader(stream);
                helpText = streamReader.ReadToEnd();
            }

            Console.Out.WriteLine(helpText);
        }
    }
}