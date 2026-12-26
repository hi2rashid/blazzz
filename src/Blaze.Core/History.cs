using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json;

namespace Blaze
{
    /// <summary>Everything known about one photo. It stays when the photo is done.</summary>
    internal sealed record PhotoRecord
    {
        public long Id { get; init; }
        /// <summary><see cref="PhotoFile.Key"/></summary>
        public string Key { get; init; } = "";
        public string? Source { get; init; }
        public string Name { get; init; } = "";
        public DateTime? Taken { get; init; }
        /// <summary>SHA-256 of the original; empty until it was on this PC.</summary>
        public string Hash { get; init; } = "";
        public long Before { get; init; }
        public PhotoState State { get; init; }
        public string? Note { get; init; }
        /// <summary>The download in the work folder, until the copy is made.</summary>
        public string? OriginalFile { get; init; }
        /// <summary>The copy on this PC: until Google has it, or for good when nothing is uploaded.</summary>
        public string? CopyFile { get; init; }
        public string? CopyHash { get; init; }
        public long? After { get; init; }
        public uint? Width { get; init; }
        public uint? Height { get; init; }
        public string? Quality { get; init; }
        public string? CopyLink { get; init; }
        /// <summary>Where the person's own backup of the original is.</summary>
        public string? KeptFile { get; init; }
        /// <summary>The copy has no location, because Google removed it from the photo before Blaze got it.</summary>
        public bool LocationRemoved { get; init; }
        /// <summary>Ticked by the person: Blaze can't see or delete originals itself.</summary>
        public bool OriginalDeleted { get; init; }
        public DateTime ChangedUtc { get; init; }
    }

    internal sealed record PhotoEvent(DateTime Utc, string What, string? Note);

    /// <summary>A run that isn't finished, so that it goes on after the app or the PC was restarted.</summary>
    internal sealed record SavedRun
    {
        public long Id { get; init; }
        /// <summary>The choice made on Google's page; null for photos from this PC.</summary>
        public string? Session { get; init; }
        /// <summary>When Google closes the choice; null when unknown.</summary>
        public DateTime? SessionEndsUtc { get; init; }
        public IReadOnlyList<string> Paths { get; init; } = Array.Empty<string>();
        public bool Uploads { get; init; }
        /// <summary>Whose library the copies go to.</summary>
        public string? Account { get; init; }
        public string? AlbumId { get; init; }
        public string Quality { get; init; } = "";
        /// <summary>Where the copies go when nothing is uploaded.</summary>
        public string? Copies { get; init; }
        /// <summary>For the photos while they are worked on.</summary>
        public string? WorkFolder { get; init; }
    }

    internal enum HistoryFilter
    {
        All,
        Done,
        ToResume,
        Skipped,
        Failed,
        Lost,
        NotDeleted,
    }

    internal sealed record HistoryTotals(int Done, int ToResume, int Skipped, int Failed, int Lost, int NotDeleted, long Before, long After);

    /// <summary>
    /// The permanent record of every photo and every step, in a SQLite database on this PC. Every change is on the disk
    /// before the method returns, so after a crash or a power cut the work goes on from the last step written here.
    /// </summary>
    internal sealed class History : IDisposable
    {
        private const string UNFINISHED = "('Waiting','Downloading','Downloaded','Compressing','Shrunk','Uploading')";
        private const string DONE = "('Confirmed','SavedOnPc')";
        private const string SCHEMA = """
            CREATE TABLE IF NOT EXISTS runs(
                id INTEGER PRIMARY KEY, started TEXT NOT NULL, ended TEXT, result TEXT, session TEXT, session_ends TEXT, paths TEXT NOT NULL,
                uploads INTEGER NOT NULL, account TEXT, album TEXT, quality TEXT NOT NULL, copies TEXT, work TEXT);
            CREATE TABLE IF NOT EXISTS photos(
                id INTEGER PRIMARY KEY, key TEXT NOT NULL UNIQUE, run INTEGER REFERENCES runs(id), source TEXT, name TEXT NOT NULL, taken TEXT,
                hash TEXT NOT NULL, size INTEGER NOT NULL, state TEXT NOT NULL, note TEXT, original_file TEXT, copy_file TEXT, copy_hash TEXT,
                copy_size INTEGER, copy_width INTEGER, copy_height INTEGER, quality TEXT, copy_link TEXT, copy_id TEXT, kept_file TEXT,
                location_removed INTEGER NOT NULL, original_deleted INTEGER NOT NULL DEFAULT 0, changed TEXT NOT NULL, thumbnail BLOB);
            CREATE INDEX IF NOT EXISTS photos_hash ON photos(hash);
            CREATE INDEX IF NOT EXISTS photos_run ON photos(run, state);
            CREATE INDEX IF NOT EXISTS photos_state ON photos(state);
            CREATE TABLE IF NOT EXISTS events(id INTEGER PRIMARY KEY, photo INTEGER NOT NULL REFERENCES photos(id), at TEXT NOT NULL, what TEXT NOT NULL, note TEXT);
            CREATE INDEX IF NOT EXISTS events_photo ON events(photo);
            PRAGMA user_version = 1;
            """;
        private const string COLUMNS = "id,key,source,name,taken,hash,size,state,note,original_file,copy_file,copy_hash,copy_size,copy_width,copy_height,quality,copy_link,kept_file,location_removed,original_deleted,changed";

        private readonly string _path;
        private readonly object _gate = new();
        private readonly SqliteConnection _db;

        /// <param name="backup">Used when the history itself is damaged or gone.</param>
        public History(string path, string? backup = null)
        {
            _path = Path.GetFullPath(path);
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            bool isNew = File.Exists(_path) == false;
            if (isNew == false)
            {
                if (TryOpen() is SqliteConnection db)
                {
                    _db = db;
                    return;
                }

                SetAside();
            }

            if (backup != null && File.Exists(backup))
            {
                File.Copy(backup, _path);
                if (TryOpen() is SqliteConnection db)
                {
                    _db = db;
                    Problem = $"Your photo history was {(isNew ? "missing" : "damaged")}, so {AppName.NAME} uses its backup from {File.GetLastWriteTime(backup).ToString("d MMM yyyy, HH:mm", CultureInfo.InvariantCulture)}.";
                    return;
                }

                SetAside();
            }

            _db = TryOpen() ?? throw new IOException($"The photo history can't be saved in {Path.GetDirectoryName(_path)}.");
            if (isNew == false)
            {
                Problem = $"Your photo history was damaged and there was no backup, so {AppName.NAME} starts a new one. The damaged file is kept.";
            }
        }

        /// <summary>What the person has to know about the history itself; null when all is well.</summary>
        public string? Problem { get; }

        /// <summary>For tests: called before (false) and after (true) every step is written.</summary>
        internal Action<PhotoState, bool>? Writing { get; set; }

        public void Dispose()
        {
            lock (_gate)
            {
                _db.Dispose();
            }
        }

        // ---- Runs

        /// <summary>Starts a run with these photos. An earlier unfinished one ends: its photos stay in the history as stopped.</summary>
        /// <param name="skipped">Chosen, but they can't be shrunk.</param>
        public SavedRun StartRun(SavedRun run, IReadOnlyList<PhotoFile> photos, IEnumerable<PhotoFile> skipped)
        {
            lock (_gate)
            {
                using SqliteTransaction transaction = _db.BeginTransaction();
                foreach (long open in Query("SELECT id FROM runs WHERE ended IS NULL", r => r.GetInt64(0)))
                {
                    End(open, "Replaced");
                }

                Execute("INSERT INTO runs(started,session,session_ends,paths,uploads,account,album,quality,copies,work) VALUES($now,$session,$ends,$paths,$uploads,$account,$album,$quality,$copies,$work)",
                    ("$now", Now()), ("$session", run.Session), ("$ends", Time(run.SessionEndsUtc)), ("$paths", JsonConvert.SerializeObject(run.Paths)), ("$uploads", run.Uploads),
                    ("$account", run.Account), ("$album", run.AlbumId), ("$quality", run.Quality), ("$copies", run.Copies), ("$work", run.WorkFolder));
                long id = Query("SELECT last_insert_rowid()", r => r.GetInt64(0)).Single();
                foreach (PhotoFile photo in photos)
                {
                    Add(id, photo, PhotoState.Waiting);
                }

                foreach (PhotoFile photo in skipped)
                {
                    Add(null, photo, PhotoState.LeftAlone);
                }

                transaction.Commit();
                return run with { Id = id };
            }
        }

        public void SetWorkFolder(long run, string folder) => Write("UPDATE runs SET work=$folder WHERE id=$run", ("$folder", folder), ("$run", run));

        public void SetAlbum(long run, string album) => Write("UPDATE runs SET album=$album WHERE id=$run", ("$album", album), ("$run", run));

        /// <summary>What is left stays in the history as stopped, and can be chosen again.</summary>
        public void EndRun(long run, string result)
        {
            lock (_gate)
            {
                using SqliteTransaction transaction = _db.BeginTransaction();
                End(run, result);
                transaction.Commit();
            }
        }

        /// <summary>Null when every run has finished.</summary>
        public SavedRun? OpenRun() => Read("SELECT id,session,session_ends,paths,uploads,account,album,quality,copies,work FROM runs WHERE ended IS NULL ORDER BY id DESC LIMIT 1", r => new SavedRun
        {
            Id = r.GetInt64(0), Session = Text(r, 1), SessionEndsUtc = Time(Text(r, 2)), Paths = JsonConvert.DeserializeObject<List<string>>(r.GetString(3)) ?? new(), Uploads = r.GetBoolean(4),
            Account = Text(r, 5), AlbumId = Text(r, 6), Quality = r.GetString(7), Copies = Text(r, 8), WorkFolder = Text(r, 9),
        }).FirstOrDefault();

        /// <summary>What a run still has to do; what failed is tried once more.</summary>
        public IReadOnlyList<PhotoRecord> Pending(long run) => Records($"run=$run AND (state IN {UNFINISHED} OR state='Failed')", "size DESC, name", ("$run", run));

        public (int Total, int Done) Progress(long run) =>
            Read($"SELECT count(*), count(CASE WHEN state NOT IN {UNFINISHED} AND state<>'Failed' THEN 1 END) FROM photos WHERE run=$run", r => (r.GetInt32(0), r.GetInt32(1)), ("$run", run)).Single();

        /// <summary>The photos of a run that was stopped or that Google cut off.</summary>
        public (int Count, DateTime? From, DateTime? To) Left(long run) =>
            Read("SELECT count(*), min(taken), max(taken) FROM photos WHERE run=$run AND state='Stopped'", r => (r.GetInt32(0), Time(Text(r, 1)), Time(Text(r, 2))), ("$run", run)).Single();

        // ---- The steps of one photo

        public PhotoRecord? Get(string key) => Records("key=$key", "id", ("$key", key)).FirstOrDefault();

        public void Step(string key, PhotoState state, string? note = null) => Step(key, state, note, "");

        /// <summary>The original is complete in the work folder.</summary>
        public void Downloaded(string key, PhotoFile file) => Step(key, PhotoState.Downloaded, null, ",original_file=$file,hash=$hash,size=$size,taken=coalesce($taken,taken),thumbnail=coalesce($thumbnail,thumbnail)",
            ("$file", file.Path), ("$hash", file.Hash), ("$size", file.Size), ("$taken", Time(file.Taken)), ("$thumbnail", file.Thumbnail));

        /// <summary>The copy is complete on this PC; the download is no longer needed.</summary>
        public void Shrunk(string key, string copy, string copyHash, long size, uint width, uint height, string quality, string? kept) =>
            Step(key, PhotoState.Shrunk, null, ",original_file=NULL,copy_file=$file,copy_hash=$hash,copy_size=$size,copy_width=$width,copy_height=$height,quality=$quality,kept_file=coalesce($kept,kept_file)",
                ("$file", copy), ("$hash", copyHash), ("$size", size), ("$width", width), ("$height", height), ("$quality", quality), ("$kept", kept));

        public void Confirmed(string key, string id, string? link) => Step(key, PhotoState.Confirmed, null, ",copy_file=NULL,copy_id=$copy,copy_link=$link", ("$copy", id), ("$link", link));

        private void Step(string key, PhotoState state, string? note, string more, params (string, object?)[] values)
        {
            Writing?.Invoke(state, false);
            lock (_gate)
            {
                using SqliteTransaction transaction = _db.BeginTransaction();
                Execute($"UPDATE photos SET state=$state,note=$note,changed=$now{more} WHERE key=$key", values.Concat(new (string, object?)[] { ("$state", state.ToString()), ("$note", note), ("$now", Now()), ("$key", key) }).ToArray());
                Execute("INSERT INTO events(photo,at,what,note) SELECT id,$now,$state,$note FROM photos WHERE key=$key", ("$now", Now()), ("$state", state.ToString()), ("$note", note), ("$key", key));
                transaction.Commit();
            }

            Writing?.Invoke(state, true);
        }

        public void SetDeleted(PhotoRecord photo, bool deleted)
        {
            lock (_gate)
            {
                using SqliteTransaction transaction = _db.BeginTransaction();
                Execute("UPDATE photos SET original_deleted=$deleted WHERE id=$id", ("$deleted", deleted), ("$id", photo.Id));
                Execute("INSERT INTO events(photo,at,what) VALUES($id,$now,$what)", ("$id", photo.Id), ("$now", Now()), ("$what", deleted ? "OriginalDeleted" : "OriginalNotDeleted"));
                transaction.Commit();
            }
        }

        // ---- Looking things up

        /// <summary>Photos whose copy Google Photos has confirmed. Their originals can be deleted.</summary>
        public IReadOnlyList<PhotoRecord> Photos => Records("state='Confirmed'", "id");

        /// <summary>The same photo, finished earlier, whatever its name.</summary>
        public PhotoRecord? Find(string hash) => Records("hash=$hash AND state='Confirmed'", "id", ("$hash", hash)).FirstOrDefault();

        /// <summary>
        /// The same photo, finished after it came another way: chosen on Google's page or in an album download. Google
        /// removes details only from the first, so the files differ. Two copies of one original would only take space.
        /// </summary>
        public PhotoRecord? FindOtherWay(PhotoFile photo) => photo.Taken == null ? null
            : Records($"name=$name AND taken=$taken AND state='Confirmed' AND source IS {(photo.Source == null ? "NOT " : "")}NULL", "id", ("$name", photo.Name), ("$taken", Time(photo.Taken))).FirstOrDefault();

        /// <summary>The <see cref="PhotoFile.Key"/> of every finished photo.</summary>
        public HashSet<string> Keys => Read("SELECT key,hash FROM photos WHERE state='Confirmed'", r => new[] { r.GetString(0), r.GetString(1) }).SelectMany(k => k).Where(k => k != "").ToHashSet();

        public IReadOnlyList<PhotoRecord> List(HistoryFilter filter, int count) => Records(Where(filter), "changed DESC, id DESC LIMIT " + count.ToString(CultureInfo.InvariantCulture));

        public HistoryTotals Totals()
        {
            string Count(HistoryFilter filter) => $"count(CASE WHEN {Where(filter)} THEN 1 END)";
            return Read($"SELECT {Count(HistoryFilter.Done)},{Count(HistoryFilter.ToResume)},{Count(HistoryFilter.Skipped)},{Count(HistoryFilter.Failed)},{Count(HistoryFilter.Lost)},{Count(HistoryFilter.NotDeleted)}," +
                $"total(CASE WHEN {Where(HistoryFilter.Done)} THEN size END),total(CASE WHEN {Where(HistoryFilter.Done)} THEN copy_size END) FROM photos",
                r => new HistoryTotals(r.GetInt32(0), r.GetInt32(1), r.GetInt32(2), r.GetInt32(3), r.GetInt32(4), r.GetInt32(5), (long)r.GetDouble(6), (long)r.GetDouble(7))).Single();
        }

        public IReadOnlyList<PhotoEvent> Events(long photo) =>
            Read("SELECT at,what,note FROM events WHERE photo=$photo ORDER BY id", r => new PhotoEvent(Time(r.GetString(0))!.Value, r.GetString(1), Text(r, 2)), ("$photo", photo));

        public byte[]? Thumbnail(long photo) => Read("SELECT thumbnail FROM photos WHERE id=$photo", r => r.IsDBNull(0) ? null : (byte[])r.GetValue(0), ("$photo", photo)).FirstOrDefault();

        private static string Where(HistoryFilter filter) => filter switch
        {
            HistoryFilter.Done => $"state IN {DONE}",
            HistoryFilter.ToResume => $"(state='Stopped' OR state IN {UNFINISHED})",
            HistoryFilter.Skipped => "state='LeftAlone'",
            HistoryFilter.Failed => "state='Failed'",
            HistoryFilter.Lost => $"(state IN {DONE} AND location_removed=1)",
            HistoryFilter.NotDeleted => "(state='Confirmed' AND original_deleted=0)",
            _ => "1=1",
        };

        // ---- Backup and earlier versions

        /// <summary>A complete copy of the history. Work can go on meanwhile.</summary>
        public void Backup(string to)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            string part = to + ".part";
            File.Delete(part);
            using (SqliteConnection db = new(ConnectionString()))
            {
                db.Open();
                using SqliteCommand command = db.CreateCommand();
                command.CommandText = "VACUUM INTO $to";
                command.Parameters.AddWithValue("$to", part);
                command.ExecuteNonQuery();
            }

            File.Move(part, to, true);
        }

        /// <summary>A finished photo from the list that versions before 0.6 kept.</summary>
        public void Import(IEnumerable<(PhotoRecord Photo, byte[]? Thumbnail)> photos)
        {
            lock (_gate)
            {
                using SqliteTransaction transaction = _db.BeginTransaction();
                foreach ((PhotoRecord p, byte[]? thumbnail) in photos)
                {
                    Execute("INSERT OR IGNORE INTO photos(key,source,name,taken,hash,size,state,copy_size,copy_link,location_removed,original_deleted,changed,thumbnail) VALUES($key,$source,$name,$taken,$hash,$size,'Confirmed',$after,$link,$lost,$deleted,$changed,$thumbnail)",
                        ("$key", p.Key), ("$source", p.Source), ("$name", p.Name), ("$taken", Time(p.Taken)), ("$hash", p.Hash), ("$size", p.Before), ("$after", p.After), ("$link", p.CopyLink),
                        ("$lost", p.LocationRemoved), ("$deleted", p.OriginalDeleted), ("$changed", Time(p.ChangedUtc)), ("$thumbnail", thumbnail));
                    Execute("INSERT INTO events(photo,at,what) SELECT id,$at,'Confirmed' FROM photos WHERE key=$key", ("$at", Time(p.ChangedUtc)), ("$key", p.Key));
                }

                transaction.Commit();
            }
        }

        // ---- SQLite

        private void Add(long? run, PhotoFile photo, PhotoState state)
        {
            if (photo.Source != null)
            {
                // Chosen again after Google closed the choice, in case Google calls the photo differently this time.
                Execute("UPDATE photos SET key=$key,source=$key WHERE NOT EXISTS(SELECT 1 FROM photos WHERE key=$key) AND id=(SELECT id FROM photos WHERE source LIKE 'google:%' AND name=$name AND size=$size AND size>0 AND state='Stopped' LIMIT 1)",
                    ("$key", photo.Key), ("$name", photo.Name), ("$size", photo.Size));
            }

            (string, object?)[] values =
            {
                ("$key", photo.Key), ("$run", run), ("$source", photo.Source), ("$name", photo.Name), ("$taken", Time(photo.Taken)), ("$hash", photo.Hash), ("$size", photo.Size), ("$state", state.ToString()),
                ("$note", photo.NotYet), ("$lost", photo.LocationRemoved), ("$now", Now()), ("$thumbnail", photo.Thumbnail),
            };
            Execute("INSERT INTO photos(key,run,source,name,taken,hash,size,state,note,location_removed,changed,thumbnail) VALUES($key,$run,$source,$name,$taken,$hash,$size,$state,$note,$lost,$now,$thumbnail) " +
                $"ON CONFLICT(key) DO UPDATE SET run=$run,name=$name,taken=coalesce($taken,taken),size=$size,state=$state,note=$note,location_removed=$lost,changed=$now,thumbnail=coalesce($thumbnail,thumbnail) WHERE $run IS NOT NULL", values);
            if (run != null)
            {
                Execute("INSERT INTO events(photo,at,what) SELECT id,$now,'Chosen' FROM photos WHERE key=$key", ("$now", Now()), ("$key", photo.Key));
            }
        }

        private void End(long run, string result)
        {
            Execute($"INSERT INTO events(photo,at,what,note) SELECT id,$now,'Stopped',$result FROM photos WHERE run=$run AND state IN {UNFINISHED}", ("$now", Now()), ("$result", result), ("$run", run));
            Execute($"UPDATE photos SET state='Stopped',original_file=NULL,copy_file=NULL,changed=$now WHERE run=$run AND state IN {UNFINISHED}", ("$now", Now()), ("$run", run));
            Execute("UPDATE runs SET ended=$now,result=$result WHERE id=$run", ("$now", Now()), ("$result", result), ("$run", run));
        }

        private string ConnectionString() => new SqliteConnectionStringBuilder { DataSource = _path, Pooling = false }.ToString();

        /// <summary>Null when the file is damaged.</summary>
        private SqliteConnection? TryOpen()
        {
            SqliteConnection db = new(ConnectionString());
            try
            {
                db.Open();
                using SqliteCommand command = db.CreateCommand();
                command.CommandText = "PRAGMA quick_check";
                if ((string?)command.ExecuteScalar() == "ok")
                {
                    // FULL: a step that is written survives a power cut.
                    command.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; PRAGMA foreign_keys=ON;" + SCHEMA;
                    command.ExecuteNonQuery();
                    return db;
                }
            }
            catch (SqliteException e) when (e.SqliteErrorCode is 11 or 26) // damaged, or not a database
            {
            }
            catch
            {
                db.Dispose();
                throw;
            }

            db.Dispose();
            return null;
        }

        private void SetAside()
        {
            string aside = _path + ".damaged-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);
            foreach (string ending in new[] { "", "-wal", "-shm" })
            {
                if (File.Exists(_path + ending))
                {
                    File.Move(_path + ending, aside + ending);
                }
            }
        }

        private void Write(string sql, params (string, object?)[] values)
        {
            lock (_gate)
            {
                Execute(sql, values);
            }
        }

        private List<T> Read<T>(string sql, Func<SqliteDataReader, T> row, params (string, object?)[] values)
        {
            lock (_gate)
            {
                return Query(sql, row, values);
            }
        }

        private List<PhotoRecord> Records(string where, string order, params (string, object?)[] values) => Read($"SELECT {COLUMNS} FROM photos WHERE {where} ORDER BY {order}", r => new PhotoRecord
        {
            Id = r.GetInt64(0), Key = r.GetString(1), Source = Text(r, 2), Name = r.GetString(3), Taken = Time(Text(r, 4)), Hash = r.GetString(5), Before = r.GetInt64(6),
            State = Enum.Parse<PhotoState>(r.GetString(7)), Note = Text(r, 8), OriginalFile = Text(r, 9), CopyFile = Text(r, 10), CopyHash = Text(r, 11),
            After = r.IsDBNull(12) ? null : r.GetInt64(12), Width = r.IsDBNull(13) ? null : (uint)r.GetInt64(13), Height = r.IsDBNull(14) ? null : (uint)r.GetInt64(14),
            Quality = Text(r, 15), CopyLink = Text(r, 16), KeptFile = Text(r, 17), LocationRemoved = r.GetBoolean(18), OriginalDeleted = r.GetBoolean(19), ChangedUtc = Time(r.GetString(20))!.Value,
        }, values);

        private void Execute(string sql, params (string, object?)[] values)
        {
            using SqliteCommand command = Command(sql, values);
            command.ExecuteNonQuery();
        }

        private List<T> Query<T>(string sql, Func<SqliteDataReader, T> row, params (string, object?)[] values)
        {
            using SqliteCommand command = Command(sql, values);
            using SqliteDataReader reader = command.ExecuteReader();
            List<T> rows = new();
            while (reader.Read())
            {
                rows.Add(row(reader));
            }

            return rows;
        }

        private SqliteCommand Command(string sql, (string Name, object? Value)[] values)
        {
            SqliteCommand command = _db.CreateCommand();
            command.CommandText = sql;
            foreach ((string name, object? value) in values)
            {
                command.Parameters.AddWithValue(name, value ?? DBNull.Value);
            }

            return command;
        }

        private static string Now() => Time(DateTime.UtcNow)!;

        /// <summary>Keeps what kind of time it is: cameras write local time, everything else here is UTC.</summary>
        private static string? Time(DateTime? time) => time?.ToString("O", CultureInfo.InvariantCulture);

        private static DateTime? Time(string? text) => text == null ? null : DateTime.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

        private static string? Text(SqliteDataReader reader, int column) => reader.IsDBNull(column) ? null : reader.GetString(column);

        /// <summary>The whole history as a table that Excel opens.</summary>
        public void Export(string path)
        {
            StringBuilder csv = new("Name,Taken,Status,Reason,Original bytes,Copy bytes,Copy width,Copy height,Quality,Lost,Original deleted,Kept original,Copy link,Last change (UTC),Original SHA-256\r\n");
            foreach (PhotoRecord p in Records("1=1", "id"))
            {
                csv.AppendJoin(',', new object?[]
                {
                    p.Name, p.Taken?.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), p.State, p.Note, p.Before, p.After, p.Width, p.Height, p.Quality,
                    p.LocationRemoved ? "Location (removed by Google)" : "", p.OriginalDeleted ? "yes" : "no", p.KeptFile, p.CopyLink, p.ChangedUtc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), p.Hash,
                }.Select(Cell)).Append("\r\n");
            }

            File.WriteAllText(path, csv.ToString(), new UTF8Encoding(true)); // Excel needs the mark to read names in any language
        }

        private static string Cell(object? value)
        {
            string text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
            // Excel would run a name such as "=1+1" as a formula.
            text = text.Length > 0 && "=+-@\t\r".Contains(text[0]) ? "'" + text : text;
            return text.AsSpan().IndexOfAny("\",\r\n") < 0 ? text : $"\"{text.Replace("\"", "\"\"")}\"";
        }
    }
}
