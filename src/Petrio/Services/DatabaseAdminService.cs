using Microsoft.Data.Sqlite;
using Petrio.Data;

namespace Petrio.Services;

/// <summary>Provides database storage information and consistent backups.</summary>
public interface IDatabaseAdminService
{
    /// <summary>Gets the size in bytes of the main database file.</summary>
    long SizeBytes();

    /// <summary>Creates a consistent SQLite snapshot, deleted when the stream closes.</summary>
    Stream Backup();
}

/// <inheritdoc cref="IDatabaseAdminService"/>
public sealed class DatabaseAdminService(Database database) : IDatabaseAdminService
{
    /// <inheritdoc/>
    public long SizeBytes() => new FileInfo(database.Path).Length;

    /// <inheritdoc/>
    public Stream Backup()
    {
        var path = Path.GetTempFileName();
        var opened = false;
        try
        {
            using (var source = database.Open())
            using (var destination = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false,
            }.ToString()))
            {
                destination.Open();
                source.BackupDatabase(destination);
            }

            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                65536, FileOptions.Asynchronous | FileOptions.DeleteOnClose | FileOptions.SequentialScan);
            opened = true;
            return stream;
        }
        finally
        {
            if (!opened)
            {
                File.Delete(path);
            }
        }
    }
}
