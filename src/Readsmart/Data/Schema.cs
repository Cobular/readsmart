using Microsoft.Data.Sqlite;

namespace Readsmart.Data;

public static class Schema
{
    /// <summary>Applied in order; <c>user_version</c> records how many have run. Only ever append.</summary>
    private static readonly string[] Migrations = [Initial];

    public static void Migrate(SqliteConnection connection)
    {
        var version = connection.Scalar<int>("PRAGMA user_version");
        if (version > Migrations.Length)
        {
            throw new InvalidOperationException(
                $"The database is at schema {version}, newer than this build's {Migrations.Length}. Run a newer image.");
        }

        for (var next = version; next < Migrations.Length; next++)
        {
            using var transaction = connection.BeginTransaction();
            connection.Run(Migrations[next]);
            connection.Run($"PRAGMA user_version = {next + 1}");
            transaction.Commit();
        }
    }

    private const string Initial = """
        CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL) WITHOUT ROWID;

        -- One authentik account. `id` is the provider's hashed `sub`.
        CREATE TABLE users (
            id                  TEXT PRIMARY KEY,
            name                TEXT,
            created_at          TEXT NOT NULL,
            last_seen_at        TEXT NOT NULL,
            token               BLOB,
            token_state         TEXT NOT NULL DEFAULT 'none' CHECK (token_state IN ('none', 'ok', 'rejected')),
            connected_at        TEXT,
            webhook_key         TEXT UNIQUE,
            webhook_secret      BLOB,
            last_webhook_at     TEXT,
            backfill_state      TEXT NOT NULL DEFAULT 'none' CHECK (backfill_state IN ('none', 'documents', 'highlights', 'done')),
            backfill_page       TEXT,
            backfill_started_at TEXT,
            backfill_total      INTEGER,
            reader_cursor       TEXT,
            export_cursor       TEXT,
            last_sync_at        TEXT,
            last_sweep_at       TEXT,
            last_error          TEXT,
            last_error_at       TEXT
        ) WITHOUT ROWID;

        CREATE TABLE documents (
            rid              INTEGER PRIMARY KEY AUTOINCREMENT,
            user_id          TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            id               TEXT NOT NULL,
            source           TEXT NOT NULL CHECK (source IN ('reader', 'readwise')),
            url              TEXT NOT NULL,
            source_url       TEXT,
            title            TEXT NOT NULL DEFAULT '',
            author           TEXT NOT NULL DEFAULT '',
            site             TEXT NOT NULL DEFAULT '',
            summary          TEXT NOT NULL DEFAULT '',
            notes            TEXT NOT NULL DEFAULT '',
            tags             TEXT NOT NULL DEFAULT '[]',
            tags_text        TEXT NOT NULL DEFAULT '',
            category         TEXT NOT NULL DEFAULT '',
            location         TEXT NOT NULL DEFAULT '',
            image_url        TEXT,
            word_count       INTEGER,
            reading_time     TEXT,
            reading_progress REAL NOT NULL DEFAULT 0,
            published_at     TEXT,
            saved_at         TEXT,
            updated_at       TEXT,
            first_opened_at  TEXT,
            last_opened_at   TEXT,
            content_hash     TEXT,
            passage_count    INTEGER NOT NULL DEFAULT 0,
            highlight_count  INTEGER NOT NULL DEFAULT 0,
            synced_at        TEXT NOT NULL,
            UNIQUE (user_id, id)
        );
        CREATE INDEX documents_saved ON documents (user_id, location, saved_at);

        -- Highlights and notes. `rid` stays null until the parent document arrives.
        CREATE TABLE annotations (
            user_id    TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            id         TEXT NOT NULL,
            source     TEXT NOT NULL CHECK (source IN ('reader', 'readwise')),
            kind       TEXT NOT NULL CHECK (kind IN ('highlight', 'note')),
            parent_id  TEXT NOT NULL,
            rid        INTEGER REFERENCES documents(rid) ON DELETE CASCADE,
            text       TEXT NOT NULL DEFAULT '',
            note       TEXT NOT NULL DEFAULT '',
            tags       TEXT NOT NULL DEFAULT '[]',
            url        TEXT,
            position   INTEGER,
            created_at TEXT,
            synced_at  TEXT NOT NULL,
            PRIMARY KEY (user_id, id)
        ) WITHOUT ROWID;
        CREATE INDEX annotations_document ON annotations (rid);
        CREATE INDEX annotations_parent ON annotations (user_id, parent_id);

        -- What search matches. A passage's text never changes in place: an edit is a delete
        -- and an insert, and AUTOINCREMENT never reuses an ID, so an embedding that finishes
        -- late can't land on different text.
        --   meta       title, author, site and summary; embedded, not in passages_fts
        --   passage    a piece of the full text, numbered from 1 by `ord`
        --   highlight  highlighted text and its note
        --   note       a note with no highlight text of its own
        CREATE TABLE passages (
            pid           INTEGER PRIMARY KEY AUTOINCREMENT,
            user_id       TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            rid           INTEGER NOT NULL REFERENCES documents(rid) ON DELETE CASCADE,
            kind          TEXT NOT NULL CHECK (kind IN ('meta', 'passage', 'highlight', 'note')),
            ord           INTEGER NOT NULL DEFAULT 0,
            annotation_id TEXT,
            heading       TEXT NOT NULL DEFAULT '',
            text          TEXT NOT NULL,
            overlap       INTEGER NOT NULL DEFAULT 0,
            tokens        INTEGER NOT NULL DEFAULT 0,
            embedded      INTEGER NOT NULL DEFAULT 0
        );
        CREATE INDEX passages_document ON passages (rid, kind, ord);
        CREATE INDEX passages_user ON passages (user_id, embedded);
        CREATE INDEX passages_annotation ON passages (user_id, annotation_id) WHERE annotation_id IS NOT NULL;

        -- 32-bit floats, unit length, as plain bytes.
        CREATE TABLE vectors (
            pid INTEGER PRIMARY KEY REFERENCES passages(pid) ON DELETE CASCADE,
            vec BLOB NOT NULL
        );

        CREATE VIRTUAL TABLE documents_fts USING fts5 (
            title, author, site, tags_text, summary, notes,
            content = 'documents', content_rowid = 'rid',
            tokenize = 'porter unicode61 remove_diacritics 2'
        );
        CREATE VIRTUAL TABLE documents_tri USING fts5 (
            title, author, site, tags_text,
            content = 'documents', content_rowid = 'rid',
            tokenize = 'trigram'
        );
        CREATE VIRTUAL TABLE passages_fts USING fts5 (
            text, heading,
            content = 'passages', content_rowid = 'pid',
            tokenize = 'porter unicode61 remove_diacritics 2'
        );

        CREATE TRIGGER documents_ai AFTER INSERT ON documents BEGIN
            INSERT INTO documents_fts (rowid, title, author, site, tags_text, summary, notes)
            VALUES (new.rid, new.title, new.author, new.site, new.tags_text, new.summary, new.notes);
            INSERT INTO documents_tri (rowid, title, author, site, tags_text)
            VALUES (new.rid, new.title, new.author, new.site, new.tags_text);
        END;
        CREATE TRIGGER documents_ad AFTER DELETE ON documents BEGIN
            INSERT INTO documents_fts (documents_fts, rowid, title, author, site, tags_text, summary, notes)
            VALUES ('delete', old.rid, old.title, old.author, old.site, old.tags_text, old.summary, old.notes);
            INSERT INTO documents_tri (documents_tri, rowid, title, author, site, tags_text)
            VALUES ('delete', old.rid, old.title, old.author, old.site, old.tags_text);
        END;
        -- Moves and reading progress are the common updates, and they touch no indexed text.
        CREATE TRIGGER documents_au AFTER UPDATE ON documents
        WHEN old.title IS NOT new.title OR old.author IS NOT new.author OR old.site IS NOT new.site
          OR old.tags_text IS NOT new.tags_text OR old.summary IS NOT new.summary OR old.notes IS NOT new.notes
        BEGIN
            INSERT INTO documents_fts (documents_fts, rowid, title, author, site, tags_text, summary, notes)
            VALUES ('delete', old.rid, old.title, old.author, old.site, old.tags_text, old.summary, old.notes);
            INSERT INTO documents_fts (rowid, title, author, site, tags_text, summary, notes)
            VALUES (new.rid, new.title, new.author, new.site, new.tags_text, new.summary, new.notes);
            INSERT INTO documents_tri (documents_tri, rowid, title, author, site, tags_text)
            VALUES ('delete', old.rid, old.title, old.author, old.site, old.tags_text);
            INSERT INTO documents_tri (rowid, title, author, site, tags_text)
            VALUES (new.rid, new.title, new.author, new.site, new.tags_text);
        END;

        CREATE TRIGGER passages_ai AFTER INSERT ON passages WHEN new.kind <> 'meta' BEGIN
            INSERT INTO passages_fts (rowid, text, heading) VALUES (new.pid, new.text, new.heading);
        END;
        CREATE TRIGGER passages_ad AFTER DELETE ON passages WHEN old.kind <> 'meta' BEGIN
            INSERT INTO passages_fts (passages_fts, rowid, text, heading)
            VALUES ('delete', old.pid, old.text, old.heading);
        END;
        CREATE TRIGGER passages_au AFTER UPDATE OF text, heading ON passages WHEN new.kind <> 'meta' BEGIN
            INSERT INTO passages_fts (passages_fts, rowid, text, heading)
            VALUES ('delete', old.pid, old.text, old.heading);
            INSERT INTO passages_fts (rowid, text, heading) VALUES (new.pid, new.text, new.heading);
        END;
        """;
}
