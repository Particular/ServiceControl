namespace ServiceControl.Persistence
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Text.Json;
    using Microsoft.Extensions.Logging;
    using ServiceControl.Infrastructure;

    public class PersistenceManifest
    {
        public string? Location { get; set; }

        public required string Name { get; set; }

        public required string DisplayName { get; set; }

        public required string Description { get; set; }

        // Absent on manifests for persisters that no longer ship an assembly, such as RavenDB 3.5
        public string? AssemblyName { get; set; }

        public string? TypeName { get; set; }

        // The persister's data migration library ships beside the persister assembly and loads into the persister's load context.
        // Each entry point is absent when the persister does not take that part in a migration.
        public string? MigrationAssemblyName { get; set; }

        // Implements IMigrationSourceFactory
        public string? MigrationSourceTypeName { get; set; }

        // Implements IMigrationTargetRegistration
        public string? MigrationTargetTypeName { get; set; }

        public bool IsSupported { get; set; } = true;

        public string[] Aliases { get; set; } = [];

        internal bool IsMatch(string storageType) =>
            string.Equals(Name, storageType, StringComparison.OrdinalIgnoreCase)
            || Aliases.Contains(storageType, StringComparer.Ordinal)
            || IsTypeMatch(storageType);

        bool IsTypeMatch(string storageType)
        {
            if (string.Equals(TypeName, storageType, StringComparison.Ordinal)) // Type names are case-sensitive
            {
                return true;
            }

            var type = Type.GetType(storageType);
            if (type == null)
            {
                return false;
            }

            string partiallyQualifiedName = $"{type.FullName}, {type.Assembly.GetName().Name}";
            return string.Equals(TypeName, partiallyQualifiedName, StringComparison.Ordinal);
        }
    }

    public static class PersistenceManifestLibrary
    {
        public static List<PersistenceManifest> PersistenceManifests { get; } = [];

        static PersistenceManifestLibrary()
        {
            var assemblyDirectory = GetAssemblyDirectory();

            try
            {
                PersistenceManifests.AddRange(LoadManifests(Directory.EnumerateFiles(assemblyDirectory, "persistence.manifest", SearchOption.AllDirectories)));
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to load persistence manifests from {AssemblyDirectory}", assemblyDirectory);
            }

            try
            {
                PersistenceManifests.AddRange(LoadManifests(DevelopmentPersistenceLocations.ManifestFiles));
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to load persistence manifests from development locations");
            }

            PersistenceManifests.ForEach(m => logger.LogInformation("Found persistence manifest for {ManifestDisplayName}", m.DisplayName));
        }

        // One unreadable manifest must not hide the persisters enumerated after it
        internal static List<PersistenceManifest> LoadManifests(IEnumerable<string> manifestFiles)
        {
            var manifests = new List<PersistenceManifest>();

            foreach (var manifestFile in manifestFiles)
            {
                try
                {
                    manifests.Add(DeserializeManifest(manifestFile));
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Failed to load persistence manifest {ManifestFile}", manifestFile);
                }
            }

            return manifests;
        }

        static PersistenceManifest DeserializeManifest(string manifestFile)
        {
            var manifest = JsonSerializer.Deserialize<PersistenceManifest>(File.ReadAllText(manifestFile))
                ?? throw new InvalidDataException($"The persistence manifest '{manifestFile}' is empty or invalid.");
            manifest.Location = Path.GetDirectoryName(manifestFile)
                ?? throw new InvalidDataException($"The persistence manifest '{manifestFile}' has no containing directory.");
            return manifest;
        }

        static string GetAssemblyDirectory()
        {
            var assemblyLocation = typeof(PersistenceManifestLibrary).Assembly.Location;
            return Path.GetDirectoryName(assemblyLocation)
                ?? throw new InvalidOperationException("The persistence assembly has no containing directory.");
        }

        public static PersistenceManifest? Find(string storageType)
        {
            if (storageType == null)
            {
                throw new Exception("No storageType has been configured. Either provide a Type or Name in the StorageType setting.");
            }

            var persistenceManifest = PersistenceManifests.FirstOrDefault(w => w.IsMatch(storageType));

            return persistenceManifest;
        }

        static readonly ILogger logger = LoggerUtil.CreateStaticLogger(typeof(PersistenceManifestLibrary));
    }
}

