using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace MovieLibrary;

public sealed class Db
{
    private readonly string _connString;
    // movies.db 绝对路径：批前在线备份据此定位数据目录与目标文件
    public string DbPath { get; }

    public Db(string path)
    {
        DbPath = Path.GetFullPath(path);
        _connString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            // 不开 Shared cache：WAL 本身已提供「多读单写」并发，而共享缓存下出现的
            // 表级 SQLITE_LOCKED 不走 busy_timeout 重试路径，8 个刮削 worker 叠加
            // 2 秒任务轮询时反而更容易报 database is locked。
            ForeignKeys = true,
            // 并发刮削 worker 同时写库时，Microsoft.Data.Sqlite 在超时内自动重试 SQLITE_BUSY
            DefaultTimeout = 30
        }.ToString();
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS movies(
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                title TEXT NOT NULL,
                year INTEGER,
                director TEXT NOT NULL DEFAULT '',
                cast TEXT NOT NULL DEFAULT '',
                company TEXT NOT NULL DEFAULT '',
                series TEXT NOT NULL DEFAULT '',
                original_title TEXT NOT NULL DEFAULT '',
                label TEXT NOT NULL DEFAULT '',
                source TEXT NOT NULL DEFAULT '',
                code TEXT NOT NULL DEFAULT '',
                release_date TEXT NOT NULL DEFAULT '',
                duration INTEGER NOT NULL DEFAULT 0,
                rating REAL NOT NULL DEFAULT 0,
                review TEXT NOT NULL DEFAULT '',
                comment TEXT NOT NULL DEFAULT '',
                poster TEXT NOT NULL DEFAULT '',
                thumb TEXT NOT NULL DEFAULT '',
                field_sources TEXT NOT NULL DEFAULT '{}',
                scrape_report TEXT NOT NULL DEFAULT '{}',
                locked_fields TEXT NOT NULL DEFAULT '[]',
                created_at TEXT NOT NULL DEFAULT (datetime('now','localtime')),
                deleted_at TEXT
            );
            CREATE TABLE IF NOT EXISTS movie_tags(
                movie_id INTEGER NOT NULL REFERENCES movies(id) ON DELETE CASCADE,
                tag TEXT NOT NULL COLLATE NOCASE,
                PRIMARY KEY(movie_id, tag)
            );
            -- 演员关联表：movies.cast 是显示用的冗余字符串，检索与聚合一律走这里。
            -- 旧路径按 5 种分隔符在 C# 里 split 出 facet 计数、筛选却用 LIKE '%name%'，
            -- 两套口径会让「演员墙显示 12 部、点进去 13 部」，且 LIKE 走不了索引。
            CREATE TABLE IF NOT EXISTS movie_actors(
                movie_id INTEGER NOT NULL REFERENCES movies(id) ON DELETE CASCADE,
                name TEXT NOT NULL COLLATE NOCASE,
                sort INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY(movie_id, name)
            );
            CREATE TABLE IF NOT EXISTS attachments(
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                movie_id INTEGER NOT NULL REFERENCES movies(id) ON DELETE CASCADE,
                kind TEXT NOT NULL,
                path TEXT NOT NULL,
                note TEXT NOT NULL DEFAULT '',
                source_url TEXT NOT NULL DEFAULT '',
                sort INTEGER NOT NULL DEFAULT 0
            );
            CREATE TABLE IF NOT EXISTS settings(
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL DEFAULT ''
            );
            CREATE TABLE IF NOT EXISTS tag_rules(
                source TEXT PRIMARY KEY COLLATE NOCASE,
                target TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS tag_group(
                tag TEXT PRIMARY KEY COLLATE NOCASE,
                grp TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS tags(
                name TEXT PRIMARY KEY COLLATE NOCASE
            );
            CREATE TABLE IF NOT EXISTS tag_composites(
                name TEXT PRIMARY KEY COLLATE NOCASE,
                members TEXT NOT NULL,
                level INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS actor_category(
                name TEXT PRIMARY KEY COLLATE NOCASE,
                cat TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS actor_info(
                name TEXT PRIMARY KEY COLLATE NOCASE,
                birthday TEXT NOT NULL DEFAULT '',
                height TEXT NOT NULL DEFAULT '',
                bust TEXT NOT NULL DEFAULT '',
                waist TEXT NOT NULL DEFAULT '',
                hip TEXT NOT NULL DEFAULT '',
                cup TEXT NOT NULL DEFAULT '',
                review TEXT NOT NULL DEFAULT '',
                aliases TEXT NOT NULL DEFAULT '',
                avatar TEXT NOT NULL DEFAULT '',
                gender TEXT NOT NULL DEFAULT '',
                birthplace TEXT NOT NULL DEFAULT '',
                overview TEXT NOT NULL DEFAULT '',
                provider_ids TEXT NOT NULL DEFAULT '',
                source_urls TEXT NOT NULL DEFAULT '',
                amane_id INTEGER,
                locked_fields TEXT NOT NULL DEFAULT '',
                scraped_at TEXT NOT NULL DEFAULT '',
                fail_count INTEGER NOT NULL DEFAULT 0
            );
            CREATE TABLE IF NOT EXISTS scrape_jobs(
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                code TEXT NOT NULL,
                status TEXT NOT NULL DEFAULT 'running',
                covers INTEGER NOT NULL DEFAULT 0,
                stills INTEGER NOT NULL DEFAULT 0,
                title TEXT NOT NULL DEFAULT '',
                message TEXT NOT NULL DEFAULT '',
                updated INTEGER NOT NULL DEFAULT 0,
                movie_id INTEGER,
                error_kind TEXT NOT NULL DEFAULT '',
                force INTEGER NOT NULL DEFAULT 0,
                created_at TEXT NOT NULL DEFAULT (datetime('now','localtime')),
                started_at TEXT NOT NULL DEFAULT '',
                finished_at TEXT NOT NULL DEFAULT ''
            );
            CREATE TABLE IF NOT EXISTS import_jobs(
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                root TEXT NOT NULL,
                folders TEXT NOT NULL DEFAULT '[]',
                status TEXT NOT NULL DEFAULT 'running',
                total INTEGER NOT NULL DEFAULT 0,
                done_count INTEGER NOT NULL DEFAULT 0,
                current TEXT NOT NULL DEFAULT '',
                message TEXT NOT NULL DEFAULT '',
                errors TEXT NOT NULL DEFAULT '[]',
                cancel INTEGER NOT NULL DEFAULT 0,
                created_at TEXT NOT NULL DEFAULT (datetime('now','localtime')),
                finished_at TEXT NOT NULL DEFAULT ''
            );
            CREATE TABLE IF NOT EXISTS tag_hidden(
                name TEXT PRIMARY KEY COLLATE NOCASE,
                hidden_at TEXT NOT NULL DEFAULT (datetime('now','localtime'))
            );
            CREATE TABLE IF NOT EXISTS series_rules(
                source TEXT PRIMARY KEY COLLATE NOCASE,
                target TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS saved_views(
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                name TEXT NOT NULL COLLATE NOCASE,
                state TEXT NOT NULL DEFAULT '{}',
                created_at TEXT NOT NULL DEFAULT (datetime('now','localtime'))
            );
            CREATE TABLE IF NOT EXISTS code_pool(
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                code TEXT NOT NULL COLLATE NOCASE,
                source TEXT NOT NULL DEFAULT 'manual',
                status TEXT NOT NULL DEFAULT 'pending',
                note TEXT NOT NULL DEFAULT '',
                movie_id INTEGER,
                job_id INTEGER,
                created_at TEXT NOT NULL DEFAULT (datetime('now','localtime')),
                updated_at TEXT NOT NULL DEFAULT (datetime('now','localtime'))
            );
            -- 池内活跃行（待入队/已入队）按番号去重；done/dropped 不参与，允许历史上出现过
            CREATE UNIQUE INDEX IF NOT EXISTS ux_code_pool_active ON code_pool(code) WHERE status IN('pending','queued');
            CREATE INDEX IF NOT EXISTS idx_code_pool_status ON code_pool(status, id);
            CREATE TABLE IF NOT EXISTS subscriptions(
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                kind TEXT NOT NULL DEFAULT 'actor',
                name TEXT NOT NULL COLLATE NOCASE,
                enabled INTEGER NOT NULL DEFAULT 1,
                last_scan TEXT NOT NULL DEFAULT '',
                last_result TEXT NOT NULL DEFAULT '',
                created_at TEXT NOT NULL DEFAULT (datetime('now','localtime'))
            );
            -- 同一对象只订一次；重复添加走 upsert 重新启用
            CREATE UNIQUE INDEX IF NOT EXISTS ux_subscriptions_kind_name ON subscriptions(kind, name);
            -- 演员别名收敛（P2-1）：alias → canonical。写入 chokepoint ReplaceActors 查这张表归一，
            -- 合并动作本身还负责改写存量 movie_actors/movies.cast/actor_info
            CREATE TABLE IF NOT EXISTS actor_aliases(
                alias TEXT PRIMARY KEY COLLATE NOCASE,
                canonical TEXT NOT NULL COLLATE NOCASE,
                created_at TEXT NOT NULL DEFAULT (datetime('now','localtime'))
            );
            CREATE INDEX IF NOT EXISTS idx_actor_aliases_canonical ON actor_aliases(canonical);
            -- 自动打标规则（P2-3）：条件（演员含X/厂牌是Y/制作商是Z/番号前缀P/标签含T）→ 动作（加标签/补系列）
            CREATE TABLE IF NOT EXISTS auto_rules(
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                field TEXT NOT NULL DEFAULT 'tags',
                cond_kind TEXT NOT NULL,
                cond_value TEXT NOT NULL COLLATE NOCASE,
                act_value TEXT NOT NULL,
                enabled INTEGER NOT NULL DEFAULT 1,
                created_at TEXT NOT NULL DEFAULT (datetime('now','localtime'))
            );
            -- 死号放弃账本（P2-5）：明确放弃的番号挡住雷达/订阅/池再次落池；重试即删行
            CREATE TABLE IF NOT EXISTS dead_codes(
                code TEXT PRIMARY KEY COLLATE NOCASE,
                note TEXT NOT NULL DEFAULT '',
                created_at TEXT NOT NULL DEFAULT (datetime('now','localtime'))
            );
            -- 自定义合集（P3-3）：手动圈片成有序合集，(collection_id,movie_id) 主键天然去重
            CREATE TABLE IF NOT EXISTS collections(
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                name TEXT NOT NULL COLLATE NOCASE,
                note TEXT NOT NULL DEFAULT '',
                created_at TEXT NOT NULL DEFAULT (datetime('now','localtime'))
            );
            CREATE UNIQUE INDEX IF NOT EXISTS ux_collections_name ON collections(name);
            CREATE TABLE IF NOT EXISTS collection_items(
                collection_id INTEGER NOT NULL,
                movie_id INTEGER NOT NULL,
                sort INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY(collection_id, movie_id)
            );
            CREATE INDEX IF NOT EXISTS idx_collection_items_movie ON collection_items(movie_id);
            -- 视图按名字 upsert，必须有与 ON CONFLICT(name) 匹配的唯一索引
            CREATE UNIQUE INDEX IF NOT EXISTS ux_saved_views_name ON saved_views(name);
            CREATE INDEX IF NOT EXISTS idx_movies_year ON movies(year);
            CREATE INDEX IF NOT EXISTS idx_movies_rating ON movies(rating);
            CREATE INDEX IF NOT EXISTS idx_movie_tags_tag ON movie_tags(tag);
            CREATE INDEX IF NOT EXISTS idx_movie_actors_name ON movie_actors(name);
            -- 万级片库实测：详情页按 movie_id 取剧照无索引时全表扫 24 万行（68ms），
            -- 建 (movie_id,sort,id) 覆盖索引后降到 0.03ms，且省掉 ORDER BY 的临时 B-树
            CREATE INDEX IF NOT EXISTS idx_attach_movie ON attachments(movie_id, sort, id);
            -- 任务认领/面板计数/在跑列表都按 status 过滤，扩库后 scrape_jobs 会有上万行
            CREATE INDEX IF NOT EXISTS idx_jobs_status ON scrape_jobs(status, id);
            -- 分类页聚合。必须带 WHERE deleted_at IS NULL：SQLite 对「查询条件能推出索引
            -- 条件」的部分索引才会选用，普通索引反而会被无区分度的 idx_movies_deleted_at 抢走
            CREATE INDEX IF NOT EXISTS idx_movies_company ON movies(company) WHERE deleted_at IS NULL;
            CREATE INDEX IF NOT EXISTS idx_movies_series ON movies(series) WHERE deleted_at IS NULL;
            CREATE INDEX IF NOT EXISTS idx_movies_label ON movies(label) WHERE deleted_at IS NULL;
            -- 「最近添加」排序走 created_at 而不是 id：InsertMovie 支持显式 id（导入/合并/误删恢复都会用），
            -- 此时 id 顺序不等于添加顺序。谓词与列表查询的 deleted_at IS NULL 一致才会被优化器选中。
            CREATE INDEX IF NOT EXISTS idx_movies_created_at ON movies(created_at) WHERE deleted_at IS NULL;
            """;
        cmd.ExecuteNonQuery();
        using var jobReset = conn.CreateCommand();
        jobReset.CommandText = "UPDATE scrape_jobs SET status='fail', message='重启中断，可重试' WHERE status='running'";
        jobReset.ExecuteNonQuery();
        using var importReset = conn.CreateCommand();
        importReset.CommandText = "UPDATE import_jobs SET status='fail', message='重启中断，可重试', finished_at=datetime('now','localtime') WHERE status='running'";
        importReset.ExecuteNonQuery();
        using var backfill = conn.CreateCommand();
        backfill.CommandText = "INSERT OR IGNORE INTO tags(name) SELECT DISTINCT tag FROM movie_tags";
        backfill.ExecuteNonQuery();
        // 旧版「删除标签」写的是 tag_rules(target='') 丢弃规则；语义改为隐藏后，把这些历史项迁成 tag_hidden
        using var legacyDiscard = conn.CreateCommand();
        legacyDiscard.CommandText = """
            INSERT OR IGNORE INTO tag_hidden(name) SELECT source FROM tag_rules WHERE TRIM(target) = '';
            DELETE FROM tag_rules WHERE TRIM(target) = '';
            """;
        legacyDiscard.ExecuteNonQuery();
        using var upperCode = conn.CreateCommand();
        upperCode.CommandText = "UPDATE movies SET code = UPPER(TRIM(code)) WHERE code <> UPPER(TRIM(code))";
        upperCode.ExecuteNonQuery();
        using var upperTag = conn.CreateCommand();
        // 先去重（按 UPPER(TRIM(...)) 分组保留最早一行），再统一大写；列上的 NOCASE 排序规则会让
        // 直接比较/UPDATE OR IGNORE 忽略大小写差异，因此比较处显式使用 BINARY。
        upperTag.CommandText = """
            DELETE FROM movie_tags WHERE rowid NOT IN (
                SELECT MIN(rowid) FROM movie_tags GROUP BY movie_id, UPPER(TRIM(tag)));
            UPDATE movie_tags SET tag = UPPER(TRIM(tag))
                WHERE tag <> UPPER(TRIM(tag)) COLLATE BINARY;
            DELETE FROM movie_tags WHERE tag <> UPPER(TRIM(tag)) COLLATE BINARY OR TRIM(tag) = '';

            DELETE FROM tags WHERE rowid NOT IN (
                SELECT MIN(rowid) FROM tags GROUP BY UPPER(TRIM(name)));
            UPDATE tags SET name = UPPER(TRIM(name))
                WHERE name <> UPPER(TRIM(name)) COLLATE BINARY;
            DELETE FROM tags WHERE name <> UPPER(TRIM(name)) COLLATE BINARY OR TRIM(name) = '';

            DELETE FROM tag_group WHERE rowid NOT IN (
                SELECT MIN(rowid) FROM tag_group GROUP BY UPPER(TRIM(tag)));
            UPDATE tag_group SET tag = UPPER(TRIM(tag))
                WHERE tag <> UPPER(TRIM(tag)) COLLATE BINARY;
            DELETE FROM tag_group WHERE tag <> UPPER(TRIM(tag)) COLLATE BINARY OR TRIM(tag) = '';

            DELETE FROM tag_rules WHERE rowid NOT IN (
                SELECT MIN(rowid) FROM tag_rules GROUP BY UPPER(TRIM(source)));
            UPDATE tag_rules SET source = UPPER(TRIM(source))
                WHERE source <> UPPER(TRIM(source)) COLLATE BINARY;
            DELETE FROM tag_rules WHERE source <> UPPER(TRIM(source)) COLLATE BINARY OR TRIM(source) = '';
            UPDATE tag_rules SET target = UPPER(TRIM(target))
                WHERE target <> '' AND target <> UPPER(TRIM(target)) COLLATE BINARY;
            """;
        upperTag.ExecuteNonQuery();
        NormalizeCompositeTags(conn);
        using var tagIndexes = conn.CreateCommand();
        tagIndexes.CommandText = """
            CREATE UNIQUE INDEX IF NOT EXISTS ux_movie_tags_movie_tag ON movie_tags(movie_id, tag COLLATE NOCASE);
            CREATE UNIQUE INDEX IF NOT EXISTS ux_tags_name ON tags(name COLLATE NOCASE);
            CREATE UNIQUE INDEX IF NOT EXISTS ux_tag_group_tag ON tag_group(tag COLLATE NOCASE);
            CREATE UNIQUE INDEX IF NOT EXISTS ux_tag_rules_source ON tag_rules(source COLLATE NOCASE);
            CREATE UNIQUE INDEX IF NOT EXISTS ux_tag_composites_name ON tag_composites(name COLLATE NOCASE);
            """;
        try { tagIndexes.ExecuteNonQuery(); }
        catch (SqliteException ex) { Log.Error("创建标签唯一索引失败，将在下次启动重试", ex); }
        using var info = conn.CreateCommand();
        info.CommandText = "PRAGMA table_info(movies)";
        var cols = new HashSet<string>();
        using (var r = info.ExecuteReader())
            while (r.Read()) cols.Add(r.GetString(1));
        foreach (var name in new[] { "cast", "company", "series", "code", "release_date", "original_title", "label", "source", "comment" })
            if (!cols.Contains(name))
            {
                using var alter = conn.CreateCommand();
                alter.CommandText = $"ALTER TABLE movies ADD COLUMN {name} TEXT NOT NULL DEFAULT ''";
                alter.ExecuteNonQuery();
            }
        // 影片字段锁：与 actor_info.locked_fields 同构（JSON 数组字符串），刮削写回时跳过锁定字段
        if (!cols.Contains("locked_fields"))
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE movies ADD COLUMN locked_fields TEXT NOT NULL DEFAULT '[]'";
            alter.ExecuteNonQuery();
        }
        if (!cols.Contains("duration"))
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE movies ADD COLUMN duration INTEGER NOT NULL DEFAULT 0";
            alter.ExecuteNonQuery();
        }
        if (!cols.Contains("deleted_at"))
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE movies ADD COLUMN deleted_at TEXT";
            alter.ExecuteNonQuery();
        }
        // 旧库在 ALTER 之前没有 deleted_at 列，索引必须放在补列之后创建
        using (var delIdx = conn.CreateCommand())
        {
            delIdx.CommandText = "CREATE INDEX IF NOT EXISTS idx_movies_deleted_at ON movies(deleted_at)";
            delIdx.ExecuteNonQuery();
        }
        foreach (var (name, type) in new[] { ("crop_x", "REAL"), ("crop_w", "REAL"), ("crop_rot", "INTEGER") })
            if (!cols.Contains(name))
            {
                using var alter = conn.CreateCommand();
                alter.CommandText = $"ALTER TABLE movies ADD COLUMN {name} {type}";
                alter.ExecuteNonQuery();
            }
        // 刮削溯源列：字段来源映射与各站抓取报告，JSON 文本，默认空对象
        foreach (var name in new[] { "field_sources", "scrape_report" })
            if (!cols.Contains(name))
            {
                using var alter = conn.CreateCommand();
                alter.CommandText = $"ALTER TABLE movies ADD COLUMN {name} TEXT NOT NULL DEFAULT '{{}}'";
                alter.ExecuteNonQuery();
            }
        // 待补剧照：刮削时下载失败的剧照 URL 清单（JSON 数组），重刮/补下时自动并入下载列表
        if (!cols.Contains("pending_samples"))
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE movies ADD COLUMN pending_samples TEXT NOT NULL DEFAULT '[]'";
            alter.ExecuteNonQuery();
        }
        // 封面感知哈希（P2-4）：64 位 dHash 按有符号 INTEGER 存；NULL = 未计算，体检的疑似重复封面分组用它
        if (!cols.Contains("phash"))
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE movies ADD COLUMN phash INTEGER";
            alter.ExecuteNonQuery();
        }
        // 最近打开详情抽屉的时间（P3-4）：空串 = 从没看过，「最久没看」排序（sort=unseen）用它
        if (!cols.Contains("last_viewed"))
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE movies ADD COLUMN last_viewed TEXT NOT NULL DEFAULT ''";
            alter.ExecuteNonQuery();
        }
        using var jobInfo = conn.CreateCommand();
        jobInfo.CommandText = "PRAGMA table_info(scrape_jobs)";
        var jobCols = new HashSet<string>();
        using (var r = jobInfo.ExecuteReader())
            while (r.Read()) jobCols.Add(r.GetString(1));
        if (!jobCols.Contains("error_kind"))
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE scrape_jobs ADD COLUMN error_kind TEXT NOT NULL DEFAULT ''";
            alter.ExecuteNonQuery();
        }
        // 认领时刻：每小时配额闸门的滚动窗口按它计数（重启不清零），旧行留空串不计入
        if (!jobCols.Contains("started_at"))
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE scrape_jobs ADD COLUMN started_at TEXT NOT NULL DEFAULT ''";
            alter.ExecuteNonQuery();
        }
        // 强制重刮标记：详情页「重新刮削」入队的任务置 1，认领前的本地判重延后只作用于 force=0 的批量任务
        if (!jobCols.Contains("force"))
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE scrape_jobs ADD COLUMN force INTEGER NOT NULL DEFAULT 0";
            alter.ExecuteNonQuery();
        }
        using var attInfo = conn.CreateCommand();
        attInfo.CommandText = "PRAGMA table_info(attachments)";
        var attCols = new HashSet<string>();
        using (var r = attInfo.ExecuteReader())
            while (r.Read()) attCols.Add(r.GetString(1));
        if (!attCols.Contains("source_url"))
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE attachments ADD COLUMN source_url TEXT NOT NULL DEFAULT ''";
            alter.ExecuteNonQuery();
        }
        using var aiInfo = conn.CreateCommand();
        aiInfo.CommandText = "PRAGMA table_info(actor_info)";
        var aiCols = new HashSet<string>();
        using (var r = aiInfo.ExecuteReader())
            while (r.Read()) aiCols.Add(r.GetString(1));
        foreach (var name in new[] { "review", "aliases", "avatar", "gender", "birthplace", "overview", "provider_ids", "source_urls", "locked_fields", "scraped_at" })
            if (!aiCols.Contains(name))
            {
                using var alter = conn.CreateCommand();
                alter.CommandText = $"ALTER TABLE actor_info ADD COLUMN {name} TEXT NOT NULL DEFAULT ''";
                alter.ExecuteNonQuery();
            }
        if (!aiCols.Contains("amane_id"))
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE actor_info ADD COLUMN amane_id INTEGER";
            alter.ExecuteNonQuery();
        }
        // 演员补刮退避：失败计数达上限后不再自动重试死号（手动刮削仍会重置）
        if (!aiCols.Contains("fail_count"))
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE actor_info ADD COLUMN fail_count INTEGER NOT NULL DEFAULT 0";
            alter.ExecuteNonQuery();
        }
        // 唯一索引由 Api.MergeDuplicateMovieCodes 在清理存量重复后创建；这里先尝试，已有重复时静默跳过
        try
        {
            using var codeIndex = conn.CreateCommand();
            codeIndex.CommandText = """
                CREATE UNIQUE INDEX IF NOT EXISTS ux_movies_code_active
                ON movies(code COLLATE NOCASE) WHERE code <> '' AND deleted_at IS NULL;
                """;
            codeIndex.ExecuteNonQuery();
        }
        catch (SqliteException ex) { Log.Warn("番号唯一索引暂未创建（存在重复番号），将在启动迁移中合并后重试：" + ex.Message); }
        EnsureStatistics(conn);
    }

    /// ANALYZE 触发行数阈值：日常小批扩库不重采样，累计变化到阈值或首次部署才跑
    private const int AnalyzeRowDelta = 500;

    /// <summary>
    /// 统计信息维护。SQLite 缺 sqlite_stat1 时按默认启发式选索引，会把无区分度的
    /// idx_movies_deleted_at（deleted_at 全为 NULL，实测匹配 100% 行）误判成高选择性索引，
    /// 于是每个查询都抢它、把 rating/company 等已有索引晾在一边。
    /// 万级库实测：评分排序 79ms→0.52ms、厂牌聚合 46ms→0.55ms，仅靠 ANALYZE 生效，无需改查询。
    /// </summary>
    private static void EnsureStatistics(SqliteConnection conn)
    {
        long rows;
        using (var cnt = conn.CreateCommand())
        {
            cnt.CommandText = "SELECT COUNT(*) FROM movies";
            rows = Convert.ToInt64(cnt.ExecuteScalar());
        }
        long last = -1;
        using (var get = conn.CreateCommand())
        {
            get.CommandText = "SELECT value FROM settings WHERE key='analyze_rows'";
            var v = get.ExecuteScalar();
            if (v is not null && v is not DBNull && long.TryParse((string)v, out var prev)) last = prev;
        }
        if (last >= 0 && Math.Abs(rows - last) < AnalyzeRowDelta) return;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        using (var an = conn.CreateCommand())
        {
            an.CommandText = "ANALYZE";
            an.ExecuteNonQuery();
        }
        using (var put = conn.CreateCommand())
        {
            put.CommandText = "INSERT INTO settings(key,value) VALUES('analyze_rows',$v) ON CONFLICT(key) DO UPDATE SET value=$v";
            put.Parameters.AddWithValue("$v", rows.ToString());
            put.ExecuteNonQuery();
        }
        Log.Info($"统计信息已更新（movies {rows} 条，ANALYZE 耗时 {sw.ElapsedMilliseconds}ms）");
    }

    private static void NormalizeCompositeTags(SqliteConnection conn)
    {
        var merged = new Dictionary<string, (List<string> Members, int Level)>(StringComparer.Ordinal);
        var changed = false;
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT name, members, level FROM tag_composites ORDER BY name";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var rawName = r.GetString(0);
                var name = (rawName ?? "").Trim().ToUpperInvariant();
                if (name.Length == 0) { changed = true; continue; }
                string[] members;
                try { members = JsonSerializer.Deserialize<string[]>(r.GetString(1)) ?? []; }
                catch { members = []; }
                members = members.Select(m => (m ?? "").Trim().ToUpperInvariant())
                    .Where(m => m.Length > 0).Distinct().ToArray();
                if (name != rawName || members.Length == 0) changed = true;
                if (merged.TryGetValue(name, out var old))
                {
                    merged[name] = (old.Members.Concat(members).Distinct().ToList(), Math.Max(old.Level, r.GetInt32(2)));
                    changed = true;
                }
                else merged[name] = (members.ToList(), r.GetInt32(2));
            }
        }
        if (!changed) return;
        using var tx = conn.BeginTransaction();
        using (var del = conn.CreateCommand())
        {
            del.CommandText = "DELETE FROM tag_composites";
            del.ExecuteNonQuery();
        }
        foreach (var (name, c) in merged)
        {
            if (c.Members.Count == 0) continue;
            using var ins = conn.CreateCommand();
            ins.CommandText = "INSERT OR REPLACE INTO tag_composites(name,members,level) VALUES($n,$m,$l)";
            ins.Parameters.AddWithValue("$n", name);
            ins.Parameters.AddWithValue("$m", JsonSerializer.Serialize(c.Members));
            ins.Parameters.AddWithValue("$l", c.Level);
            ins.ExecuteNonQuery();
        }
        tx.Commit();
        Log.Info($"标签迁移：已规范化复合标签 {merged.Count} 个");
    }

    public SqliteConnection Open()
    {
        var conn = new SqliteConnection(_connString);
        conn.Open();
        return conn;
    }

    public string GetSetting(string key, string def = "")
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM settings WHERE key=$k";
        cmd.Parameters.AddWithValue("$k", key);
        var v = cmd.ExecuteScalar();
        return v is null || v is DBNull ? def : (string)v;
    }

    public void SetSetting(string key, string value)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT INTO settings(key,value) VALUES($k,$v) ON CONFLICT(key) DO UPDATE SET value=$v";
        cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.AddWithValue("$v", value ?? "");
        cmd.ExecuteNonQuery();
    }
}

public record MovieInput(string Title, int? Year, string? Director, string? Cast, string? Company, string? Series, string? Code, string? ReleaseDate, int? Duration, double Rating, string? Review, string[]? Tags, string? Poster, string? OriginalTitle = null, string? Label = null, string? Source = null, string? Comment = null);

public record AttachmentDto(int Id, int MovieId, string Kind, string Path, int Sort, string SourceUrl = "");

public record MovieDto(int Id, string Title, int? Year, string Director, string Cast, string Company, string Series, string Code, string ReleaseDate, int Duration, double Rating, string Review, string Poster, string Thumb, string[] Tags, string CreatedAt, AttachmentDto[] Attachments, string OriginalTitle = "", string Label = "", string Source = "", string Comment = "", double? CropX = null, double? CropW = null, int? CropRot = null, string[]? LockedFields = null, int SamplesPending = 0);

public record MovieLocksInput(string?[]? Fields);

public record MovieRestoreInput(string? Dir, int[]? Ids);

// 列表筛选的区间与维护型条件；各项为 null/false 时等价于不加条件
public record MovieRanges(double? MaxRate, int? YearFrom, int? YearTo, int? MinDur, int? MaxDur, bool NoPoster, bool NoMeta);

public record TagRenameInput(string Source, string Target);

public record TagMergeInput(string[] Sources, string Target);

public record TagDeleteInput(string[] Tags);

public record CompositeAddInput(string Name, string[] Members);
public record CompositeDeleteInput(string[]? Names);
public record CropSpec(double W, double? X, int? Rot = null);
public record CoverCropInput(Dictionary<string, CropSpec>? Rules);
public record MovieCropInput(double? X, double? W, int? Rot = null);

public record TagAddInput(string Tag);

public record ActorCategoryInput(string Name, string Cat);

public record ActorInfoInput(string? Name, string? Birthday, string? Height, string? Bust, string? Waist, string? Hip, string? Cup, string? Review, string?[]? Aliases, string? Gender, string? Birthplace, string? Overview);

public record ActorLocksInput(string?[]? Fields);

public record ActorScrapeInput(int? AmaneId);

public record TagRuleDeleteInput(string? Source);

public record TagGroupInput(string?[] Tags, string? Grp);

public record TagGroupOrderInput(string[] Order);

public record MovieIdsInput(int[]? Ids);