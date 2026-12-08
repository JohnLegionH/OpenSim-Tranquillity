/* Copyright (c) 2026 Legion Builds
 *
 * This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/.
 */

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data.SQLite;
using System.IO;
using System.Threading;
using OpenMetaverse;

namespace SLua.ScriptEngine
{
    /// <summary>The state of a script could not be read from the store; the script is held and its saved state is left as it is.</summary>
    internal sealed class ScriptStateLoadException : Exception
    {
        public ScriptStateLoadException(UUID itemId, Exception inner) : base($"the saved state of script {itemId} could not be read: {inner?.Message}", inner) { ItemId = itemId; }

        public UUID ItemId { get; }
    }

    /// <summary>How the store treats a failed write and how long it keeps the rows it has set aside.</summary>
    internal sealed class StateStoreOptions
    {
        /// <summary>How many more times a failed write is tried; 0 tries it once.</summary>
        public int WriteRetries { get; set; } = 3;

        /// <summary>The wait before the first retry in milliseconds; each further retry waits twice as long.</summary>
        public int WriteRetryDelayMs { get; set; } = 250;

        /// <summary>Days a set-aside row is kept; 0 keeps them all.</summary>
        public int SetAsideKeepDays { get; set; } = 30;

        /// <summary>For a test: the clock the store reads.</summary>
        public Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.UtcNow;

        /// <summary>For a test: how the writer waits between tries.</summary>
        public Action<int> Wait { get; set; } = ms => { if (ms > 0) Thread.Sleep(ms); };
    }

    /// <summary>Where the scheduler hands the state it captures, and the rows it asks to be taken out of use.</summary>
    internal interface IScriptStateSink
    {
        /// <summary>Queues the state for writing; the caller does not wait for the database.</summary>
        void Save(UUID itemId, UUID assetId, byte[] state);

        /// <summary>Moves the item's row out of use with the reason (the script starts fresh and the old state stays on record).</summary>
        void Reject(UUID itemId, string reason);
    }

    /// <summary>
    /// The engine's own database of saved script state: one SQLite file in write-ahead mode, kept apart from every other engine's
    /// (a script that moves to another engine keeps its row here untouched), with a row per item and engine. The design follows what
    /// the Phlox engine's state manager learned in a running world: a busy timeout on every connection, because several regions
    /// restore from one file at once and a contended open must wait; one writer for the whole process, because two writers meet as
    /// "database is locked"; writes done off the script threads, which never wait on the database; and a read error is not
    /// "no state", because a script started fresh over a row it could not read destroys that row at its next save.
    /// A row that cannot be used is moved to a second table with its reason, never overwritten.
    /// </summary>
    internal sealed class SqliteStateStore : ISavedStateStore, IScriptStateSink, IDisposable
    {
        // Every write of every store in the process takes this lock, so there is one writer at a time.
        private static readonly object s_writerLock = new object();

        private readonly string m_engine;
        private readonly StateStoreOptions m_options;
        private readonly IEngineLog m_log;
        private readonly SQLiteConnection m_writer;
        private readonly SQLiteConnection m_reader;
        private readonly object m_readLock = new object();
        private readonly BlockingCollection<Write> m_queue = new BlockingCollection<Write>();
        private readonly Thread m_thread;

        // What is queued and not yet written, newest per item, so a read right after a save sees it.
        private readonly ConcurrentDictionary<UUID, (UUID Asset, byte[] State)> m_pending = new ConcurrentDictionary<UUID, (UUID, byte[])>();
        private long m_writesDone;
        private int m_closedWarned;

        // Used on the writer thread only.
        private bool m_failing;                 // the last write that ended failed; one warning is logged per run of failures
        private DateTimeOffset m_nextPrune;     // the earliest the next scheduled prune of set-aside rows runs
        private static readonly TimeSpan PruneEvery = TimeSpan.FromHours(24);
        private bool m_disposed;

        private enum WriteKind { Save, Delete, Reject, Retried, Prune, Marker }

        private sealed class Write
        {
            public WriteKind Kind;
            public UUID ItemId;
            public UUID AssetId;
            public byte[] State;
            public string Reason;
            public long RejectedId;
            public ManualResetEventSlim Done;
        }

        public SqliteStateStore(string databaseFile, string engineName, IEngineLog log = null, int busyTimeoutMs = 5000, StateStoreOptions options = null)
        {
            m_options = options ?? new StateStoreOptions();
            m_engine = engineName;
            m_log = log;
            string dir = Path.GetDirectoryName(databaseFile);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            string connection = $"Data Source={databaseFile};Version=3;Pooling=False;Default Timeout={Math.Max(1, busyTimeoutMs / 1000)}";
            m_writer = new SQLiteConnection(connection);
            m_writer.Open();
            lock (s_writerLock)
            {
                Execute(m_writer, "PRAGMA journal_mode=WAL");
                Execute(m_writer, "PRAGMA synchronous=NORMAL");
                Execute(m_writer, "CREATE TABLE IF NOT EXISTS script_state (item_id TEXT NOT NULL, engine TEXT NOT NULL, asset_id TEXT NOT NULL, " +
                    "state_data BLOB NOT NULL, saved_at INTEGER NOT NULL, PRIMARY KEY (item_id, engine))");
                Execute(m_writer, "CREATE TABLE IF NOT EXISTS script_state_rejected (id INTEGER PRIMARY KEY AUTOINCREMENT, item_id TEXT NOT NULL, engine TEXT NOT NULL, " +
                    "asset_id TEXT NOT NULL, state_data BLOB NOT NULL, reason TEXT NOT NULL, rejected_at INTEGER NOT NULL)");
                // A set-aside row that a retry put back is listed here, so it is not offered again; the set-aside row itself is never removed.
                Execute(m_writer, "CREATE TABLE IF NOT EXISTS script_state_retried (rejected_id INTEGER PRIMARY KEY, retried_at INTEGER NOT NULL)");
            }
            m_reader = new SQLiteConnection(connection);
            m_reader.Open();
            m_nextPrune = m_options.Clock();
            m_thread = new Thread(WriterLoop) { IsBackground = true, Name = "SLua state writer" };
            m_thread.Start();
            PruneNow(); // at start, so a store that is opened and rarely written still gets pruned
        }

        /// <summary>For a test: makes a read of the item's row fail as the database would.</summary>
        public Func<UUID, bool> FailReadFor;

        /// <summary>For a test: makes a write of the item fail on the given attempt (1 is the first try) as a full or locked database would.</summary>
        public Func<UUID, int, bool> FailWriteFor;

        /// <summary>Queues the removal of set-aside rows older than the keep time.</summary>
        public void PruneNow() => Enqueue(new Write { Kind = WriteKind.Prune });

        /// <summary>For a test: the number of rows in a table.</summary>
        internal long CountRows(string table)
        {
            lock (m_readLock)
            {
                using SQLiteCommand c = m_reader.CreateCommand();
                c.CommandText = "SELECT COUNT(*) FROM " + table;
                return (long)c.ExecuteScalar();
            }
        }

        /// <summary>How many writes the writer has done.</summary>
        public long WritesDone => Interlocked.Read(ref m_writesDone);

        /// <summary>
        /// Whether this engine has saved state for the item and asset, without using it. An error reading the store keeps ownership
        /// (answers yes, and logs): a script whose row cannot be read must not be handed to another engine.
        /// </summary>
        public bool HasSavedState(UUID itemID, UUID assetID) => HasSavedState(itemID, assetID, out _);

        /// <summary>
        /// As <see cref="HasSavedState(UUID, UUID)"/>, and says whether the answer is only the keep-ownership default because the store
        /// could not be read, so a caller that does not already hold the script can decline it.
        /// </summary>
        public bool HasSavedState(UUID itemID, UUID assetID, out bool readFailed)
        {
            readFailed = false;
            if (m_pending.TryGetValue(itemID, out var pending))
                return pending.State is { Length: > 0 } && pending.Asset == assetID; // an empty entry marks a queued removal
            try
            {
                if (FailReadFor?.Invoke(itemID) == true)
                    throw new SQLiteException(SQLiteErrorCode.IoErr, "read failed (test)");
                lock (m_readLock)
                {
                    using SQLiteCommand c = m_reader.CreateCommand();
                    c.CommandText = "SELECT 1 FROM script_state WHERE item_id = @i AND engine = @e AND asset_id = @a";
                    c.Parameters.AddWithValue("@i", itemID.ToString());
                    c.Parameters.AddWithValue("@e", m_engine);
                    c.Parameters.AddWithValue("@a", assetID.ToString());
                    return c.ExecuteScalar() != null;
                }
            }
            catch (Exception e)
            {
                m_log?.Error($"the saved state of script {itemID} could not be checked, so the script keeps its owner: {e.Message}");
                readFailed = true;
                return true;
            }
        }

        /// <summary>The state saved for the item and asset, or null when this engine has none. Throws <see cref="ScriptStateLoadException"/> when the store cannot be read.</summary>
        public byte[] Load(UUID itemId, UUID assetId)
        {
            if (m_pending.TryGetValue(itemId, out var pending))
                return pending.State is { Length: > 0 } && pending.Asset == assetId ? pending.State : null;
            try
            {
                if (FailReadFor?.Invoke(itemId) == true)
                    throw new SQLiteException(SQLiteErrorCode.IoErr, "read failed (test)");
                lock (m_readLock)
                {
                    using SQLiteCommand c = m_reader.CreateCommand();
                    c.CommandText = "SELECT state_data FROM script_state WHERE item_id = @i AND engine = @e AND asset_id = @a";
                    c.Parameters.AddWithValue("@i", itemId.ToString());
                    c.Parameters.AddWithValue("@e", m_engine);
                    c.Parameters.AddWithValue("@a", assetId.ToString());
                    return c.ExecuteScalar() as byte[];
                }
            }
            catch (Exception e)
            {
                throw new ScriptStateLoadException(itemId, e);
            }
        }

        /// <summary>Queues the state for writing; the caller does not wait for the database.</summary>
        public void Save(UUID itemId, UUID assetId, byte[] state)
        {
            lock (m_discarded)
            {
                if (m_discarded.ContainsKey(itemId))
                    return; // state of the copy from before an engine change (Discard), captured before that copy stopped
                m_pending[itemId] = (assetId, state);
                Enqueue(new Write { Kind = WriteKind.Save, ItemId = itemId, AssetId = assetId, State = state });
            }
        }

        // Items whose engine changed (Discard) and that have not loaded here since (Loading). As Phlox's StateManager.Discard.
        private readonly Dictionary<UUID, LinkedListNode<UUID>> m_discarded = new Dictionary<UUID, LinkedListNode<UUID>>();
        private readonly LinkedList<UUID> m_discardedOrder = new LinkedList<UUID>(); // oldest first, so the bound lets go the oldest mark

        /// <summary>The most removed items whose late saves are still refused; the oldest mark is let go beyond it.</summary>
        internal const int MaxRememberedRemovals = 1024;

        /// <summary>How many removed items are remembered now.</summary>
        internal int RememberedRemovals { get { lock (m_discarded) return m_discarded.Count; } }

        /// <summary>
        /// Queues the removal of this engine's row for the item (the script was deleted). Until the removal is written the item
        /// reports no state: its pending entry is an empty marker, which no read takes for state, so a check right after the
        /// call does not read the old row from the database. A save of the item that arrives after this call is dropped, as a worker
        /// that was partway through a save pass can still hand over the removed script's state; the item saves again once it
        /// loads here (<see cref="Loading"/>).
        /// </summary>
        public void Delete(UUID itemID)
        {
            lock (m_discarded)
            {
                Mark(itemID); // a worker may still be saving the script that was removed; its save is dropped until the item loads here again
                QueueRemoval(itemID);
            }
        }

        /// <summary>
        /// The region changed the item's engine: the row goes as <see cref="Delete"/> removes it, and every save of the item is
        /// dropped until it loads here again (<see cref="Loading"/>). A worker may still capture the copy from before the change
        /// (the scheduler removes it on its own thread); without this, that save would bring the old state back.
        /// </summary>
        public void Discard(UUID itemID)
        {
            lock (m_discarded)
            {
                Mark(itemID);
                QueueRemoval(itemID);
            }
        }

        /// <summary>The engine takes the item again: its saves are kept from now on.</summary>
        public void Loading(UUID itemID)
        {
            lock (m_discarded) Unmark(itemID);
        }

        // Called with the m_discarded lock held. The list of marks is bounded: the window in which a worker can still hand over a
        // removed script's state is short, so only the most recent removals matter.
        private void Mark(UUID itemID)
        {
            Unmark(itemID);
            m_discarded[itemID] = m_discardedOrder.AddLast(itemID);
            while (m_discarded.Count > MaxRememberedRemovals)
            {
                m_discarded.Remove(m_discardedOrder.First.Value);
                m_discardedOrder.RemoveFirst();
            }
        }

        private void Unmark(UUID itemID)
        {
            if (m_discarded.Remove(itemID, out LinkedListNode<UUID> node))
                m_discardedOrder.Remove(node);
        }

        private void QueueRemoval(UUID itemID)
        {
            byte[] removed = Array.Empty<byte>().Clone() as byte[]; // its own instance: the writer drops the marker only if it is still this one
            m_pending[itemID] = (UUID.Zero, removed);
            Enqueue(new Write { Kind = WriteKind.Delete, ItemId = itemID, State = removed });
        }

        /// <summary>Queues moving this engine's row for the item to the rejected table with the reason; the script starts fresh and the old state stays on record.</summary>
        public void Reject(UUID itemId, string reason)
        {
            m_pending.TryRemove(itemId, out _);
            Enqueue(new Write { Kind = WriteKind.Reject, ItemId = itemId, Reason = reason ?? "" });
        }

        /// <summary>The reason of the item's latest rejected row, or null.</summary>
        public string RejectedReason(UUID itemId) => ReadRejected(itemId, "reason") as string;

        /// <summary>The state of the item's latest rejected row, or null.</summary>
        public byte[] RejectedState(UUID itemId) => ReadRejected(itemId, "state_data") as byte[];

        /// <summary>The item's latest set-aside state that has not yet been put back by a retry, or null.</summary>
        public (long Id, byte[] State, string Reason)? PendingRejected(UUID itemId)
        {
            lock (m_readLock)
            {
                using SQLiteCommand c = m_reader.CreateCommand();
                c.CommandText = "SELECT r.id, r.state_data, r.reason FROM script_state_rejected r WHERE r.item_id = @i AND r.engine = @e " +
                    "AND NOT EXISTS (SELECT 1 FROM script_state_retried t WHERE t.rejected_id = r.id) ORDER BY r.id DESC LIMIT 1";
                c.Parameters.AddWithValue("@i", itemId.ToString());
                c.Parameters.AddWithValue("@e", m_engine);
                using SQLiteDataReader reader = c.ExecuteReader();
                if (!reader.Read())
                    return null;
                return (reader.GetInt64(0), (byte[])reader["state_data"], reader.GetString(2));
            }
        }

        /// <summary>Records that the set-aside row was put back, so a retry does not offer it again. The row itself is kept.</summary>
        public void MarkRetried(long rejectedId) => Enqueue(new Write { Kind = WriteKind.Retried, RejectedId = rejectedId });

        private object ReadRejected(UUID itemId, string column)
        {
            lock (m_readLock)
            {
                using SQLiteCommand c = m_reader.CreateCommand();
                c.CommandText = $"SELECT {column} FROM script_state_rejected WHERE item_id = @i AND engine = @e ORDER BY id DESC LIMIT 1";
                c.Parameters.AddWithValue("@i", itemId.ToString());
                c.Parameters.AddWithValue("@e", m_engine);
                return c.ExecuteScalar();
            }
        }

        /// <summary>Waits until everything queued so far is written.</summary>
        public bool Flush(int timeoutMs = 10000)
        {
            if (m_disposed)
                return true;
            using var done = new ManualResetEventSlim(false);
            Enqueue(new Write { Kind = WriteKind.Marker, Done = done });
            return done.Wait(timeoutMs);
        }

        private void Enqueue(Write write)
        {
            try { m_queue.Add(write); }
            catch (InvalidOperationException)
            {
                // The store is closed. A save that comes this late is from a worker that was slow to stop; say so once, because the state is lost.
                if (write.Kind == WriteKind.Save && Interlocked.Exchange(ref m_closedWarned, 1) == 0)
                    m_log?.Warn("the saved state store is closed, so a script's state that arrived after it was closed is not written");
                write.Done?.Set();
            }
        }

        private void WriterLoop()
        {
            foreach (Write write in m_queue.GetConsumingEnumerable())
            {
                try
                {
                    if (write.Kind != WriteKind.Marker)
                    {
                        WriteWithRetries(write);
                        RunScheduledPrune();
                    }
                }
                catch (Exception e)
                {
                    m_log?.Error($"the state writer failed on a {write.Kind} of script {write.ItemId}: {e.Message}");
                }
                finally
                {
                    if ((write.Kind == WriteKind.Save || write.Kind == WriteKind.Delete)
                        && m_pending.TryGetValue(write.ItemId, out var p) && ReferenceEquals(p.State, write.State))
                        m_pending.TryRemove(new KeyValuePair<UUID, (UUID, byte[])>(write.ItemId, p));
                    write.Done?.Set();
                }
            }
        }

        /// <summary>
        /// Writes with a bounded number of retries and a doubling wait between them, outside the process-wide writer lock so other
        /// stores are not held up. A write that still fails is given up on and logged as one warning for the whole run of failures
        /// (a full disk would otherwise log once per script on every save pass); the script keeps running and its next change saves again.
        /// </summary>
        private void WriteWithRetries(Write write)
        {
            int wait = m_options.WriteRetryDelayMs;
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    lock (s_writerLock)
                    {
                        if (FailWriteFor?.Invoke(write.ItemId, attempt) == true)
                            throw new SQLiteException(SQLiteErrorCode.Busy, "database is locked (test)");
                        Apply(write);
                    }
                    if (write.Kind != WriteKind.Prune)
                        Interlocked.Increment(ref m_writesDone);
                    m_failing = false;
                    return;
                }
                catch (Exception e)
                {
                    if (attempt > m_options.WriteRetries)
                    {
                        if (!m_failing)
                            m_log?.Warn($"the saved state of script {write.ItemId} could not be written ({write.Kind}) after {attempt} tries and is skipped; " +
                                $"later writes are tried and this is not logged again until one works: {e.Message}");
                        m_failing = true;
                        return;
                    }
                }
                m_options.Wait(wait);
                wait = wait > int.MaxValue / 2 ? int.MaxValue : wait * 2;
            }
        }

        private void RunScheduledPrune()
        {
            if (m_options.SetAsideKeepDays <= 0 || m_options.Clock() < m_nextPrune)
                return;
            m_nextPrune = m_options.Clock() + PruneEvery;
            try
            {
                lock (s_writerLock)
                    Apply(new Write { Kind = WriteKind.Prune });
            }
            catch (Exception e)
            {
                m_log?.Warn($"the set-aside saved state could not be pruned; it is tried again later: {e.Message}");
            }
        }

        private void Apply(Write write)
        {
            long now = m_options.Clock().ToUnixTimeSeconds();
            using SQLiteTransaction tx = m_writer.BeginTransaction();
            switch (write.Kind)
            {
                case WriteKind.Save:
                    Run(tx, "INSERT OR REPLACE INTO script_state (item_id, engine, asset_id, state_data, saved_at) VALUES (@i, @e, @a, @d, @t)",
                        ("@i", write.ItemId.ToString()), ("@e", m_engine), ("@a", write.AssetId.ToString()), ("@d", write.State), ("@t", now));
                    break;
                case WriteKind.Delete:
                    Run(tx, "DELETE FROM script_state WHERE item_id = @i AND engine = @e", ("@i", write.ItemId.ToString()), ("@e", m_engine));
                    break;
                case WriteKind.Reject:
                    Run(tx, "INSERT INTO script_state_rejected (item_id, engine, asset_id, state_data, reason, rejected_at) " +
                        "SELECT item_id, engine, asset_id, state_data, @r, @t FROM script_state WHERE item_id = @i AND engine = @e",
                        ("@i", write.ItemId.ToString()), ("@e", m_engine), ("@r", write.Reason), ("@t", now));
                    Run(tx, "DELETE FROM script_state WHERE item_id = @i AND engine = @e", ("@i", write.ItemId.ToString()), ("@e", m_engine));
                    break;
                case WriteKind.Prune:
                    if (m_options.SetAsideKeepDays <= 0)
                        break;
                    long cutoff = now - (long)m_options.SetAsideKeepDays * 86400L;
                    Run(tx, "DELETE FROM script_state_rejected WHERE engine = @e AND rejected_at < @c", ("@e", m_engine), ("@c", cutoff));
                    Run(tx, "DELETE FROM script_state_retried WHERE rejected_id NOT IN (SELECT id FROM script_state_rejected)");
                    break;
                case WriteKind.Retried:
                    Run(tx, "INSERT OR IGNORE INTO script_state_retried (rejected_id, retried_at) VALUES (@r, @t)", ("@r", write.RejectedId), ("@t", now));
                    break;
            }
            tx.Commit();
        }

        private void Run(SQLiteTransaction tx, string sql, params (string Name, object Value)[] parameters)
        {
            using SQLiteCommand c = m_writer.CreateCommand();
            c.Transaction = tx;
            c.CommandText = sql;
            foreach ((string name, object value) in parameters)
                c.Parameters.AddWithValue(name, value);
            c.ExecuteNonQuery();
        }

        private static void Execute(SQLiteConnection connection, string sql)
        {
            using SQLiteCommand c = connection.CreateCommand();
            c.CommandText = sql;
            c.ExecuteNonQuery();
        }

        /// <summary>Writes what is queued, stops the writer and closes the database.</summary>
        public void Dispose()
        {
            if (m_disposed)
                return;
            m_disposed = true;
            m_queue.CompleteAdding();
            if (!m_thread.Join(TimeSpan.FromSeconds(30)))
                m_log?.Error("the state writer did not finish within 30 s; the rest of its queue is not written");
            m_writer.Dispose();
            m_reader.Dispose();
            m_queue.Dispose();
        }
    }
}
