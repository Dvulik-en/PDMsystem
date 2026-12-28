using System;
using System.IO;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json;
using Avalonia.Threading;
using Npgsql;
using BKMsystem.Models;

namespace BKMsystem.Services;

public class DatabaseService
{
    private static readonly string _connectionString = "Host=BKM-01559;Port=5432;Database=postgres;Username=postgres;Password=5718;Timeout=5;";
    internal static string ConnectionString => _connectionString;

    public const string ServerHostName = "BKM-01559";
    public const string AdminContactInfo = "Погорельскому В. А.";
    public const string ServerUnavailableMessage = "Сервер в данное время недоступен. За поддержкой обратитесь к Погорельскому В. А.";

    public static event Action<string>? OnDatabaseUpdated;
    private static bool _isListeningStarted = false;
    private static bool _isDatabaseInitialized = false;
    private static readonly object _listenerLock = new();
    private static readonly object _initLock = new();

    public DatabaseService()
    {
        // Автоматически запускаем прослушиватель и оффлайн-синхронизацию при первом обращении
        StartGlobalListener();
        OfflineSyncService.EnsureStarted();
    }
    /// <summary>
    /// Вызывает локальное событие обновления таблиц для всех ViewModel
    /// </summary>
    public static void NotifyDatabaseUpdated(string tableName)
    {
        OnDatabaseUpdated?.Invoke(tableName);
    }
    // Проверка, что ошибка — это именно проблема с сетью/соединением, а не логическая ошибка SQL
    /// <summary>
    /// ВАЖНО: PostgresException (реальная ошибка САМОГО запроса — опечатка в SQL, нехватка
    /// нормы, несовпадение типов и т.п.) — это НЕ обрыв связи с сервером. PostgresException
    /// является подклассом NpgsqlException, поэтому раньше он тоже подпадал под общее правило
    /// и тихо трактовался как "нет сети": метод-обёртка просто возвращал пустой/старый
    /// результат, как будто мы оффлайн, а настоящая причина (баг в запросе) терялась
    /// НАСОВСЕМ и не оставляла следа — например, недорезанные остатки могли не показываться
    /// из-за реальной ошибки запроса, а не из-за того, что их действительно нет. Поэтому
    /// PostgresException явно исключаем из "обрыва связи" — такие ошибки должны быть видны
    /// (см. try/catch в конкретных методах, которые их логируют), а не маскироваться под офлайн.
    /// </summary>
    internal static bool IsConnectionError(Exception? ex)
    {
        if (ex == null) return false;

        var queue = new Queue<Exception>();
        var seen = new HashSet<Exception>();
        queue.Enqueue(ex);

        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (!seen.Add(cur)) continue;

            if (cur is PostgresException pg)
            {
                string state = pg.SqlState ?? "";
                if (state.StartsWith("08", StringComparison.OrdinalIgnoreCase)
                    || state.StartsWith("57P", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(state, "53300", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
                // Обычная ошибка SQL — не обрыв связи
                return false;
            }

            if (cur is NpgsqlException
                or TimeoutException
                or System.Net.Sockets.SocketException
                or EndOfStreamException
                or IOException
                or TaskCanceledException)
            {
                return true;
            }

            if (cur is AggregateException agg)
            {
                foreach (var inner in agg.InnerExceptions)
                    queue.Enqueue(inner);
            }
            else if (cur.InnerException != null)
            {
                queue.Enqueue(cur.InnerException);
            }
        }

        return false;
    }

    public static async Task<(bool IsOnline, string? ErrorMessage)> CheckServerAvailabilityAsync(int timeoutSeconds = 5)
    {
        try
        {
            var builder = new NpgsqlConnectionStringBuilder(_connectionString)
            {
                Timeout = Math.Max(1, timeoutSeconds),
                CommandTimeout = Math.Max(1, timeoutSeconds)
            };
            await using var conn = new NpgsqlConnection(builder.ConnectionString);
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand("SELECT 1;", conn);
            cmd.CommandTimeout = Math.Max(1, timeoutSeconds);
            await cmd.ExecuteScalarAsync();
            OfflineSyncService.SetOnline(true);
            return (true, null);
        }
        catch (Exception ex)
        {
            OfflineSyncService.MarkOffline();
            return (false, ex.Message);
        }
    }

    // ------------------------------------------------------------------
    //  LISTEN / NOTIFY — глобальный прослушиватель обновлений таблиц
    // ------------------------------------------------------------------
    private static void StartGlobalListener()
    {
        lock (_listenerLock)
        {
            if (_isListeningStarted) return;
            _isListeningStarted = true;
        }

        Task.Run(async () =>
        {
            var builder = new NpgsqlConnectionStringBuilder(_connectionString)
            {
                CommandTimeout = 0,
                KeepAlive = 15
            };

            while (true)
            {
                if (ServerDisconnectService.IsManualDisconnect)
                {
                    await Task.Delay(1000);
                    continue;
                }

                try
                {
                    using var listenConn = new NpgsqlConnection(builder.ConnectionString);
                    await listenConn.OpenAsync();

                    listenConn.Notification += (sender, e) =>
                    {
                        _ = Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            OnDatabaseUpdated?.Invoke(e.Payload);
                        });
                    };

                    using (var cmd = new NpgsqlCommand("LISTEN table_updated;", listenConn))
                    {
                        cmd.CommandTimeout = 0;
                        await cmd.ExecuteNonQueryAsync();
                    }

                    while (listenConn.State == System.Data.ConnectionState.Open && !ServerDisconnectService.IsManualDisconnect)
                    {
                        using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(5));
                        try
                        {
                            await listenConn.WaitAsync(cts.Token);
                        }
                        catch (OperationCanceledException)
                        {
                            // периодически проверяем IsManualDisconnect
                        }
                    }
                }
                catch
                {
                    // Обрыв сети / сервер недоступен — переподключаемся (если не отключено вручную)
                    OfflineSyncService.MarkOffline();
                    await Task.Delay(3000);
                }
            }
        });
    }

    public NpgsqlConnection CreateConnection()
    {
        var connection = new NpgsqlConnection(_connectionString);
        connection.Open();
        return connection;
    }

    // ------------------------------------------------------------------
    //  Инициализация: таблицы + функция и триггеры NOTIFY
    //  (без триггеров LISTEN никогда не получал уведомлений!)
    // ------------------------------------------------------------------
    public void InitializeDatabase(bool force = false)
    {
        lock (_initLock)
        {
            if (_isDatabaseInitialized && !force) return;
        }

        try
        {
            using (var connection = CreateConnection())
            {
                var command = connection.CreateCommand();
                command.CommandText = @"
                CREATE TABLE IF NOT EXISTS Details (
                    Id BIGSERIAL PRIMARY KEY,
                    DrawingNumber TEXT, Name TEXT, SteelGrade TEXT, Thickness DOUBLE PRECISION,
                    Dimensions TEXT, Quantity INTEGER, OrderName TEXT, ProductName TEXT,
                    UnitName TEXT, DetailType TEXT, Profile TEXT, Length DOUBLE PRECISION
                );
                CREATE INDEX IF NOT EXISTS idx_details_hierarchy ON Details (OrderName, ProductName, UnitName);

                CREATE TABLE IF NOT EXISTS PlannedTasks (
                    Id BIGSERIAL PRIMARY KEY,
                    OrderName TEXT NOT NULL, ProductName TEXT, UnitName TEXT,
                    PlannedDate TEXT NOT NULL, SheetFormat TEXT, IsUrgent INTEGER, Comment TEXT
                );
                CREATE INDEX IF NOT EXISTS idx_plannedtasks_date ON PlannedTasks (PlannedDate);

                -- Норма трудоёмкости, введённая/посчитанная ВРУЧНУЮ прямо при постановке
                -- (используется для ""срочной дорезки"" — там нет строки в ведомости и, значит,
                -- нет соответствующей записи в UnitLaborNorms). NULL для обычных заданий —
                -- у них норма по-прежнему берётся из UnitLaborNorms по Заказ/Изделие/Узел.
                ALTER TABLE PlannedTasks ADD COLUMN IF NOT EXISTS ManualNormSeconds DOUBLE PRECISION;
                ALTER TABLE PlannedTasks ADD COLUMN IF NOT EXISTS CreatedAt TIMESTAMP DEFAULT now();
                ALTER TABLE PlannedTasks ADD COLUMN IF NOT EXISTS TargetThickness DOUBLE PRECISION;
                ALTER TABLE PlannedTasks ADD COLUMN IF NOT EXISTS TargetSteelGrade TEXT;
                ALTER TABLE PlannedTasks ADD COLUMN IF NOT EXISTS IsNormalPlan INTEGER NOT NULL DEFAULT 1;

                CREATE TABLE IF NOT EXISTS CuttingPrograms (
                    Id BIGSERIAL PRIMARY KEY,
                    TaskId INTEGER NOT NULL,
                    Material TEXT NOT NULL,
                    Thickness DOUBLE PRECISION DEFAULT 0,
                    Cipher TEXT,
                    Length DOUBLE PRECISION,
                    Width DOUBLE PRECISION,
                    ProgramCode TEXT NOT NULL,
                    Quantity INTEGER DEFAULT 1,
                    IsReady INTEGER DEFAULT 0
                );

                -- Трудоёмкость плазменной резки на узел (Заказ/Изделие/Узел) — из листа
                -- ""Трудоёмкость"" ведомости. Отдельная таблица, а не колонка в Details,
                -- потому что относится к узлу ЦЕЛИКОМ, а не к отдельной детали.
                CREATE TABLE IF NOT EXISTS UnitLaborNorms (
                    OrderName TEXT NOT NULL,
                    ProductName TEXT NOT NULL,
                    UnitName TEXT NOT NULL,
                    PlasmaCuttingSeconds DOUBLE PRECISION NOT NULL,
                    PRIMARY KEY (OrderName, ProductName, UnitName)
                );

                -- Разбивка одного планового задания (PlannedTasks) по нескольким дням.
                -- Гибко: любое число дней, любое распределение часов между ними (не только
                -- ""пополам на 2 дня"") — задаётся списком (дата, выделенные секунды) целиком
                -- через SetTaskSegments. Если у задания нет строк здесь — оно целиком стоит
                -- на своей PlannedDate (старое поведение, как до этой фичи).
                CREATE TABLE IF NOT EXISTS PlanTaskSegments (
                    Id BIGSERIAL PRIMARY KEY,
                    TaskId INTEGER NOT NULL REFERENCES PlannedTasks(Id) ON DELETE CASCADE,
                    PlannedDate TEXT NOT NULL,
                    AllocatedSeconds DOUBLE PRECISION NOT NULL,
                    SortOrder INTEGER NOT NULL DEFAULT 0,
                    UNIQUE (TaskId, PlannedDate)
                );
                CREATE INDEX IF NOT EXISTS idx_segments_date ON PlanTaskSegments (PlannedDate);

                -- На случай, если таблица уже существовала до добавления колонки
                -- (старые базы, поднятые до этой правки).
                ALTER TABLE PlanTaskSegments ADD COLUMN IF NOT EXISTS SortOrder INTEGER NOT NULL DEFAULT 0;

                -- Разрешение на вторую смену (17:00–22:00) для КОНКРЕТНОГО дня. По умолчанию
                -- рабочий день режется ровно по 17:00 — то, что не влезло, остаётся
                -- ""недорезанным остатком"" в правой панели плиток, а не расползается само по
                -- себе на вторую смену. ПДО явно включает смену кнопкой на колонке дня.
                CREATE TABLE IF NOT EXISTS PlanDaySettings (
                    PlannedDate TEXT PRIMARY KEY,
                    Shift2Enabled INTEGER NOT NULL DEFAULT 0
                );

                -- Нормы резки на плазме из собственной базы АДЖАН (скорость реза и время
                -- прожига по марке стали / толщине / режиму тока-газа) — используются, чтобы
                -- прикинуть время СРОЧНОЙ дорезки детали, у которой ещё нет готовой нормы в
                -- ведомости (UnitLaborNorms). Наполняется один раз при первом запуске из
                -- CncCuttingNormsSeedData (см. SeedCncCuttingNormsIfEmpty) — дальше её можно
                -- будет донабрать/поправить прямо в БД, ничего не пересобирая.
                CREATE TABLE IF NOT EXISTS CncCuttingNorms (
                    Id BIGSERIAL PRIMARY KEY,
                    SteelGrade TEXT NOT NULL,
                    AmpMode TEXT NOT NULL,
                    ThicknessMm DOUBLE PRECISION NOT NULL,
                    CuttingSpeedMmPerMin DOUBLE PRECISION NOT NULL,
                    PiercingTimeSec DOUBLE PRECISION NOT NULL
                );
                CREATE INDEX IF NOT EXISTS idx_cncnorms_grade_thickness ON CncCuttingNorms (SteelGrade, ThicknessMm);

                CREATE TABLE IF NOT EXISTS AppSchemaFlags (
                    FlagKey TEXT PRIMARY KEY,
                    AppliedAt TIMESTAMP DEFAULT now()
                );

                CREATE TABLE IF NOT EXISTS manual_cut_approvals (
                    Id BIGSERIAL PRIMARY KEY,
                    OrderName TEXT NOT NULL,
                    ProductName TEXT NOT NULL,
                    UnitName TEXT NOT NULL,
                    TargetThickness DOUBLE PRECISION,
                    TargetSteelGrade TEXT,
                    TaskId INTEGER,
                    Status TEXT NOT NULL DEFAULT 'Pending',
                    RequestedBy TEXT NOT NULL,
                    RequestedAt TIMESTAMP NOT NULL DEFAULT now(),
                    RequestComment TEXT NOT NULL DEFAULT '',
                    ReviewedBy TEXT,
                    ReviewedAt TIMESTAMP,
                    ReviewComment TEXT NOT NULL DEFAULT ''
                );
                CREATE INDEX IF NOT EXISTS idx_mca_status ON manual_cut_approvals (Status);
                CREATE INDEX IF NOT EXISTS idx_mca_hierarchy ON manual_cut_approvals (OrderName, ProductName, UnitName);

                -- Функция, отправляющая NOTIFY с именем изменённой таблицы
                CREATE OR REPLACE FUNCTION notify_table_update() RETURNS trigger AS $func$
                BEGIN
                    PERFORM pg_notify('table_updated', lower(TG_TABLE_NAME));
                    RETURN NULL;
                END;
                $func$ LANGUAGE plpgsql;

                -- Триггеры создаём только если их ещё нет в системном каталоге pg_trigger,
                -- чтобы не вешать AccessExclusiveLock на таблицы при каждом запуске приложения.
                DO $$
                BEGIN
                    IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'trg_notify_details') THEN
                        CREATE TRIGGER trg_notify_details AFTER INSERT OR UPDATE OR DELETE ON Details
                            FOR EACH STATEMENT EXECUTE FUNCTION notify_table_update();
                    END IF;
                    IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'trg_notify_planned') THEN
                        CREATE TRIGGER trg_notify_planned AFTER INSERT OR UPDATE OR DELETE ON PlannedTasks
                            FOR EACH STATEMENT EXECUTE FUNCTION notify_table_update();
                    END IF;
                    IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'trg_notify_cutting') THEN
                        CREATE TRIGGER trg_notify_cutting AFTER INSERT OR UPDATE OR DELETE ON CuttingPrograms
                            FOR EACH STATEMENT EXECUTE FUNCTION notify_table_update();
                    END IF;
                    IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'trg_notify_labornorms') THEN
                        CREATE TRIGGER trg_notify_labornorms AFTER INSERT OR UPDATE OR DELETE ON UnitLaborNorms
                            FOR EACH STATEMENT EXECUTE FUNCTION notify_table_update();
                    END IF;
                    IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'trg_notify_segments') THEN
                        CREATE TRIGGER trg_notify_segments AFTER INSERT OR UPDATE OR DELETE ON PlanTaskSegments
                            FOR EACH STATEMENT EXECUTE FUNCTION notify_table_update();
                    END IF;
                    IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'trg_notify_daysettings') THEN
                        CREATE TRIGGER trg_notify_daysettings AFTER INSERT OR UPDATE OR DELETE ON PlanDaySettings
                            FOR EACH STATEMENT EXECUTE FUNCTION notify_table_update();
                    END IF;
                    IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'trg_notify_manual_cut_approvals') THEN
                        CREATE TRIGGER trg_notify_manual_cut_approvals AFTER INSERT OR UPDATE OR DELETE ON manual_cut_approvals
                            FOR EACH STATEMENT EXECUTE FUNCTION notify_table_update();
                    END IF;
                END $$;";
                command.ExecuteNonQuery();
            }
            OfflineSyncService.SetOnline(true);
            SeedCncCuttingNormsIfEmpty();
            RunOneTimeBackfillsIfNeeded();
            EnsurePlannedTasksSheetColumns();
            lock (_initLock) { _isDatabaseInitialized = true; }
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            // Нет связи — таблицы создадутся при следующем удачном запуске/синхронизации
            OfflineSyncService.MarkOffline();
        }
    }

    private void EnsurePlannedTasksSheetColumns()
    {
        try
        {
            using var conn = CreateConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                ALTER TABLE PlannedTasks ADD COLUMN IF NOT EXISTS TargetThickness DOUBLE PRECISION;
                ALTER TABLE PlannedTasks ADD COLUMN IF NOT EXISTS TargetSteelGrade TEXT;
                ALTER TABLE PlannedTasks ADD COLUMN IF NOT EXISTS IsNormalPlan INTEGER NOT NULL DEFAULT 1;
                UPDATE PlannedTasks
                SET IsNormalPlan = 0
                WHERE IsNormalPlan = 1 AND ManualNormSeconds IS NOT NULL AND TargetThickness IS NULL AND COALESCE(IsUrgent, 0) = 1;";
            cmd.ExecuteNonQuery();
            NotifyDatabaseUpdated("plantasksegments");
            NotifyDatabaseUpdated("plannedtasks");
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            OfflineSyncService.MarkOffline();
        }
    }

    private void RunOneTimeBackfillsIfNeeded()
    {
        const string migrationKey = "details_backfill_v2";
        try
        {
            using (var conn = CreateConnection())
            using (var checkCmd = conn.CreateCommand())
            {
                checkCmd.CommandText = "SELECT 1 FROM AppSchemaFlags WHERE FlagKey = @k LIMIT 1;";
                checkCmd.Parameters.AddWithValue("@k", migrationKey);
                if (checkCmd.ExecuteScalar() != null)
                    return;
            }

            BackfillDetailsCuttingLength();
            BackfillDetailsThicknessAndCleanKeys();

            using (var conn = CreateConnection())
            using (var markCmd = conn.CreateCommand())
            {
                markCmd.CommandText = "INSERT INTO AppSchemaFlags (FlagKey) VALUES (@k) ON CONFLICT DO NOTHING;";
                markCmd.Parameters.AddWithValue("@k", migrationKey);
                markCmd.ExecuteNonQuery();
            }
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            // Оффлайн — выполнится при следующем подключении
        }
    }

    /// <summary>Разово заполняет CncCuttingNorms из встроенного набора данных (снят с реальной
    /// базы CNC-раскроя завода, машина "Plasma") — только если таблица ещё пустая, чтобы не
    /// плодить дубликаты при каждом запуске и не затирать ручные правки/довнесённые строки.</summary>
    private void SeedCncCuttingNormsIfEmpty()
    {
        try
        {
            using var connection = CreateConnection();

            var checkCmd = connection.CreateCommand();
            checkCmd.CommandText = "SELECT COUNT(*) FROM CncCuttingNorms;";
            long existing = (long)checkCmd.ExecuteScalar()!;
            if (existing > 0) return;

            using var transaction = connection.BeginTransaction();
            foreach (var row in CncCuttingNormsSeedData.Rows)
            {
                var ins = connection.CreateCommand();
                ins.Transaction = transaction;
                ins.CommandText = @"
                    INSERT INTO CncCuttingNorms (SteelGrade, AmpMode, ThicknessMm, CuttingSpeedMmPerMin, PiercingTimeSec)
                    VALUES (@grade, @amp, @thickness, @speed, @pierce);";
                ins.Parameters.AddWithValue("@grade", row.SteelGrade);
                ins.Parameters.AddWithValue("@amp", row.AmpMode);
                ins.Parameters.AddWithValue("@thickness", row.ThicknessMm);
                ins.Parameters.AddWithValue("@speed", row.CuttingSpeedMmPerMin);
                ins.Parameters.AddWithValue("@pierce", row.PiercingTimeSec);
                ins.ExecuteNonQuery();
            }
            transaction.Commit();
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            // Нет связи — досеется при следующем удачном запуске.
        }
    }

    /// <summary>Пересчитывает Details.Length из уже сохранённого текста Details.Dimensions по
    /// актуальной формуле (см. ExcelParserService.ComputeCuttingLength): раньше при импорте
    /// длина реза бралась как ПОСЛЕДНЕЕ число в строке размеров, из-за чего для круглых деталей
    /// вида "Ø115" (одно число) она всегда получалась 0 — это и заметил технолог на детали
    /// "Заглушка" при расчёте срочной дорезки. Формула детерминирована и зависит только от уже
    /// сохранённого Dimensions, поэтому безопасно гонять на каждом запуске (самолечение при
    /// доработке формулы в будущем), а не только один раз — лишних дублей это не создаёт,
    /// строки не добавляются, только числится колонка Length. Обновляем только реально
    /// изменившиеся строки, чтобы не поднимать зря триггеры NOTIFY на всей таблице Details.</summary>
    private void BackfillDetailsCuttingLength()
    {
        try
        {
            using var connection = CreateConnection();

            var selectCmd = connection.CreateCommand();
            selectCmd.CommandText = "SELECT Id, Dimensions, Length FROM Details;";
            var updates = new List<(long Id, double NewLength)>();
            using (var reader = selectCmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    long id = reader.GetInt64(0);
                    string dims = reader.IsDBNull(1) ? "" : reader.GetString(1);
                    double oldLength = reader.IsDBNull(2) ? 0 : reader.GetDouble(2);
                    double newLength = ExcelParserService.ComputeCuttingLength(dims);
                    if (Math.Abs(newLength - oldLength) > 0.01)
                        updates.Add((id, newLength));
                }
            }
            if (updates.Count == 0) return;

            using var transaction = connection.BeginTransaction();
            foreach (var (id, newLength) in updates)
            {
                var upd = connection.CreateCommand();
                upd.Transaction = transaction;
                upd.CommandText = "UPDATE Details SET Length = @len WHERE Id = @id;";
                upd.Parameters.AddWithValue("@len", newLength);
                upd.Parameters.AddWithValue("@id", id);
                upd.ExecuteNonQuery();
            }
            transaction.Commit();
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            // Нет связи — пересчитается при следующем удачном запуске.
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[План] BackfillDetailsCuttingLength: ошибка запроса — {ex}");
            Console.Error.WriteLine($"[План] BackfillDetailsCuttingLength: ошибка запроса — {ex}");
        }
    }

    /// <summary>
    /// Исправляет исторически неверно вычисленные толщины (например 9 мм из "09Г2С" или 3 мм из "Ст3")
    /// и очищает ключи OrderName/ProductName/UnitName от старых префиксов ("Заказ: ", "Продукция: ", "Узел: ").
    /// </summary>
    private void BackfillDetailsThicknessAndCleanKeys()
    {
        try
        {
            using var connection = CreateConnection();
            var updates = new List<(long Id, double NewThickness, string Order, string Product, string Unit)>();
            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = "SELECT Id, SteelGrade, Dimensions, Thickness, OrderName, ProductName, UnitName FROM Details;";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    long id = r.GetInt64(0);
                    string steel = r.IsDBNull(1) ? "" : r.GetString(1);
                    string dims = r.IsDBNull(2) ? "" : r.GetString(2);
                    double oldTh = r.IsDBNull(3) ? 0 : r.GetDouble(3);
                    string ord = r.IsDBNull(4) ? "" : r.GetString(4);
                    string prod = r.IsDBNull(5) ? "" : r.GetString(5);
                    string unit = r.IsDBNull(6) ? "" : r.GetString(6);

                    double parsedTh = Detail.ParseThickness(steel, dims);
                    double newTh = parsedTh > 0 ? parsedTh : oldTh;
                    string cOrd = BomCodeNormalizer.CleanHierarchyKey(ord);
                    string cProd = BomCodeNormalizer.CleanHierarchyKey(prod);
                    string cUnit = BomCodeNormalizer.CleanHierarchyKey(unit);

                    if (Math.Abs(newTh - oldTh) > 0.01 || cOrd != ord || cProd != prod || cUnit != unit)
                    {
                        updates.Add((id, newTh, cOrd, cProd, cUnit));
                    }
                }
            }

            if (updates.Count > 0)
            {
                using var tx = connection.BeginTransaction();
                foreach (var u in updates)
                {
                    using var upd = connection.CreateCommand();
                    upd.Transaction = tx;
                    upd.CommandText = @"
                        UPDATE Details
                        SET Thickness = @th, OrderName = @o, ProductName = @p, UnitName = @u
                        WHERE Id = @id;";
                    upd.Parameters.AddWithValue("@th", u.NewThickness);
                    upd.Parameters.AddWithValue("@o", u.Order);
                    upd.Parameters.AddWithValue("@p", u.Product);
                    upd.Parameters.AddWithValue("@u", u.Unit);
                    upd.Parameters.AddWithValue("@id", u.Id);
                    upd.ExecuteNonQuery();
                }
                tx.Commit();
            }
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            // Оффлайн — выполнится при следующем подключении
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"BackfillDetailsThicknessAndCleanKeys: {ex.Message}");
        }
    }

    /// <summary>
    /// Полная очистка рабочих/тестовых таблиц (сохраняет пользователей и справочник режимов CncCuttingNorms).
    /// </summary>
    public bool ClearAllOperationalData()
    {
        try
        {
            new NestingRepository().EnsureTables();
            new StockRepository().EnsureTable();
            using var connection = CreateConnection();
            using var tx = connection.BeginTransaction();
            using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"
                DELETE FROM PlanTaskSegments;
                DELETE FROM CuttingPrograms;
                DELETE FROM PlannedTasks;
                DELETE FROM PlanDaySettings;
                DELETE FROM cutting_sheet_tasks;
                DELETE FROM nesting_parts;
                DELETE FROM cutting_files;
                DELETE FROM cutting_sheets;
                DELETE FROM sheet_reservations;
                DELETE FROM CuttingDelayReasons;
                DELETE FROM manual_cut_approvals;
                DELETE FROM app_notifications;
                DELETE FROM stock_remnants;
                DELETE FROM UnitLaborNorms;
                DELETE FROM Details;";
            cmd.ExecuteNonQuery();
            tx.Commit();

            OfflineSyncService.ClearOperationalCaches();

            NotifyDatabaseUpdated("details");
            NotifyDatabaseUpdated("unitlabornorms");
            NotifyDatabaseUpdated("plannedtasks");
            NotifyDatabaseUpdated("plantasksegments");
            NotifyDatabaseUpdated("plandaysettings");
            NotifyDatabaseUpdated("manual_cut_approvals");
            NotifyDatabaseUpdated("cutting_sheets");
            NotifyDatabaseUpdated("stock_remnants");
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void InitPlanTable() => InitializeDatabase();
    public void InitCuttingProgramsTable() => InitializeDatabase();

    // ------------------------------------------------------------------
    //  ЗАПИСЬ: публичные методы с оффлайн-поддержкой
    //  Возвращают true — записано на сервер сразу, false — ушло в локальную очередь.
    // ------------------------------------------------------------------

    public bool ClearOrderDetails(string orderName)
    {
        if (string.IsNullOrWhiteSpace(orderName)) return true;

        if (OfflineSyncService.IsOnline)
        {
            try
            {
                ClearOrderDetailsDirect(orderName);
                return true;
            }
            catch (Exception ex) when (IsConnectionError(ex))
            {
                OfflineSyncService.MarkOffline();
            }
        }

        OfflineSyncService.Enqueue(new PendingOperation
        {
            OpType = OpTypes.ClearOrder,
            PayloadJson = JsonSerializer.Serialize(orderName)
        });
        return false;
    }

    /// <summary>Старая сигнатура — обёртка для совместимости.</summary>
    public bool SaveDetails(List<Detail> details, string orderName, string productName, string unitName)
    {
        var rows = details.Select(d => new DetailRowDto
        {
            Detail = d,
            OrderName = orderName,
            ProductName = productName,
            UnitName = unitName
        }).ToList();
        return SaveRows(rows);
    }

    /// <summary>Пакетное сохранение деталей (одна транзакция вместо транзакции на каждую деталь).</summary>
    public bool SaveRows(List<DetailRowDto> rows)
    {
        if (rows.Count == 0) return true;

        if (OfflineSyncService.IsOnline)
        {
            try
            {
                SaveRowsDirect(rows);
                OfflineSyncService.SetOnline(true);
                return true;
            }
            catch (Exception ex) when (IsConnectionError(ex))
            {
                OfflineSyncService.MarkOffline();
            }
        }

        OfflineSyncService.Enqueue(new PendingOperation
        {
            OpType = OpTypes.SaveDetails,
            PayloadJson = JsonSerializer.Serialize(rows)
        });
        return false;
    }

    /// <summary>
    /// Атомарная замена ведомостей: очистка указанных заказов + вставка всех деталей
    /// (+ норм трудоёмкости по узлам) в ОДНОЙ транзакции. При сбое — не остаётся
    /// «полупустых» заказов.
    /// </summary>
    public bool ReplaceStatement(List<string> ordersToClear, List<DetailRowDto> rows, List<UnitLaborNormDto> laborNorms)
    {
        if (OfflineSyncService.IsOnline)
        {
            try
            {
                ReplaceStatementDirect(ordersToClear, rows, laborNorms);
                OfflineSyncService.SetOnline(true);
                return true;
            }
            catch (Exception ex) when (IsConnectionError(ex))
            {
                OfflineSyncService.MarkOffline();
            }
        }

        OfflineSyncService.Enqueue(new PendingOperation
        {
            OpType = OpTypes.ReplaceStatement,
            PayloadJson = JsonSerializer.Serialize(new ReplaceStatementPayload
            {
                OrdersToClear = ordersToClear,
                Rows = rows,
                LaborNorms = laborNorms
            })
        });
        return false;
    }

    /// <summary>Старая сигнатура (без норм трудоёмкости) — оставлена для совместимости
    /// с уже скомпилированным кодом/локальной очередью старого формата.</summary>
    public bool ReplaceStatement(List<string> ordersToClear, List<DetailRowDto> rows)
        => ReplaceStatement(ordersToClear, rows, new List<UnitLaborNormDto>());

    /// <summary>
    /// Сохранение задания планирования.
    /// Возвращает Id задания (> 0) при записи на сервер или -1, если задание
    /// сохранено локально и будет отправлено при восстановлении связи
    /// (программы раскроя при этом сгенерируются автоматически на этапе синхронизации).
    /// </summary>
    public int SavePlanEntry(PlanEntry entry)
    {
        if (OfflineSyncService.IsOnline)
        {
            try
            {
                int id = SavePlanEntryDirect(entry);
                OfflineSyncService.SetOnline(true);
                return id;
            }
            catch (Exception ex) when (IsConnectionError(ex))
            {
                OfflineSyncService.MarkOffline();
            }
        }

        OfflineSyncService.Enqueue(new PendingOperation
        {
            OpType = OpTypes.SavePlan,
            PayloadJson = JsonSerializer.Serialize(entry)
        });
        return -1;
    }

    public bool SaveCuttingProgramsForTask(int taskId, string orderName, string productName, string unitName)
    {
        if (OfflineSyncService.IsOnline)
        {
            try
            {
                SaveCuttingProgramsForTaskDirect(taskId, orderName, productName, unitName);
                return true;
            }
            catch (Exception ex) when (IsConnectionError(ex))
            {
                OfflineSyncService.MarkOffline();
            }
        }

        OfflineSyncService.Enqueue(new PendingOperation
        {
            OpType = OpTypes.GenPrograms,
            PayloadJson = JsonSerializer.Serialize(new GenProgramsPayload
            {
                TaskId = taskId,
                OrderName = orderName,
                ProductName = productName,
                UnitName = unitName
            })
        });
        return false;
    }

    // ------------------------------------------------------------------
    //  ЗАПИСЬ: прямые методы (вызываются при живом соединении и при синхронизации)
    // ------------------------------------------------------------------

    internal void ClearOrderDetailsDirect(string orderName)
    {
        using (var connection = CreateConnection())
        {
            var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM Details WHERE OrderName = @order;";
            command.Parameters.AddWithValue("@order", orderName);
            command.ExecuteNonQuery();
        }
        NotifyDatabaseUpdated("details");
    }

    internal void SaveRowsDirect(List<DetailRowDto> rows)
    {
        using (var connection = CreateConnection())
        {
            InsertRows(connection, null, rows);
        }
        NotifyDatabaseUpdated("details");
    }

    internal void ReplaceStatementDirect(List<string> ordersToClear, List<DetailRowDto> rows, List<UnitLaborNormDto> laborNorms)
    {
        using (var connection = CreateConnection())
        {
            using (var transaction = connection.BeginTransaction())
            {
                foreach (var order in ordersToClear.Distinct())
                {
                    var del = connection.CreateCommand();
                    del.Transaction = transaction;
                    del.CommandText = "DELETE FROM Details WHERE OrderName = @order;";
                    del.Parameters.AddWithValue("@order", order);
                    del.ExecuteNonQuery();

                    var delNorms = connection.CreateCommand();
                    delNorms.Transaction = transaction;
                    delNorms.CommandText = "DELETE FROM UnitLaborNorms WHERE OrderName = @order;";
                    delNorms.Parameters.AddWithValue("@order", order);
                    delNorms.ExecuteNonQuery();
                }

                InsertRows(connection, transaction, rows);
                UpsertLaborNormsRows(connection, transaction, laborNorms);

                transaction.Commit();
            }
        }

        NotifyDatabaseUpdated("details");
        NotifyDatabaseUpdated("unitlabornorms");
    }

    /// <summary>Старая сигнатура (без норм трудоёмкости) — для обратной совместимости
    /// с уже сериализованными в локальной очереди операциями старого формата.</summary>
    internal void ReplaceStatementDirect(List<string> ordersToClear, List<DetailRowDto> rows)
        => ReplaceStatementDirect(ordersToClear, rows, new List<UnitLaborNormDto>());

    private static void InsertRows(NpgsqlConnection connection, NpgsqlTransaction? transaction, List<DetailRowDto> rows)
    {
        foreach (var row in rows)
        {
            var detail = row.Detail;
            var command = connection.CreateCommand();
            command.Transaction = transaction;

            command.CommandText = @"
                INSERT INTO Details (
                    DrawingNumber, Name, SteelGrade, Thickness, Dimensions,
                    Quantity, OrderName, ProductName, UnitName, DetailType, Profile, Length
                )
                VALUES (
                    @drawing, @name, @steel, @thickness, @dims,
                    @qty, @order, @product, @unit, @type, @profile, @length
                );";

            string cleanOrder = BomCodeNormalizer.CleanHierarchyKey(row.OrderName);
            string cleanProduct = BomCodeNormalizer.CleanHierarchyKey(row.ProductName);
            string cleanUnit = BomCodeNormalizer.CleanHierarchyKey(row.UnitName);

            command.Parameters.AddWithValue("@drawing", detail.DrawingNumber ?? "");
            command.Parameters.AddWithValue("@name", detail.Name ?? "");
            command.Parameters.AddWithValue("@steel", detail.SteelGrade ?? "");
            command.Parameters.AddWithValue("@thickness", detail.Thickness);
            command.Parameters.AddWithValue("@dims", detail.Dimensions ?? "");
            command.Parameters.AddWithValue("@qty", detail.Quantity);
            command.Parameters.AddWithValue("@order", string.IsNullOrWhiteSpace(cleanOrder) ? "Без заказа" : cleanOrder);
            command.Parameters.AddWithValue("@product", string.IsNullOrWhiteSpace(cleanProduct) ? "Без категории" : cleanProduct);
            command.Parameters.AddWithValue("@unit", string.IsNullOrWhiteSpace(cleanUnit) ? "Общий узел" : cleanUnit);
            command.Parameters.AddWithValue("@type", detail.DetailType ?? "Лист");
            command.Parameters.AddWithValue("@profile", detail.Profile ?? "");
            command.Parameters.AddWithValue("@length", detail.Length);

            command.ExecuteNonQuery();
        }
    }

    /// <summary>Пишет (или обновляет) нормы трудоёмкости на плазменную резку по узлам.
    /// ON CONFLICT — потому что в одном заказе теоретически может встретиться повтор
    /// ключа (Заказ/Изделие/Узел), а падать транзакцией из-за этого не нужно.</summary>
    private static void UpsertLaborNormsRows(NpgsqlConnection connection, NpgsqlTransaction? transaction, List<UnitLaborNormDto> norms)
    {
        foreach (var n in norms)
        {
            var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = @"
                INSERT INTO UnitLaborNorms (OrderName, ProductName, UnitName, PlasmaCuttingSeconds)
                VALUES (@order, @product, @unit, @seconds)
                ON CONFLICT (OrderName, ProductName, UnitName)
                DO UPDATE SET PlasmaCuttingSeconds = EXCLUDED.PlasmaCuttingSeconds;";

            string cleanOrder = BomCodeNormalizer.CleanHierarchyKey(n.OrderName);
            string cleanProduct = BomCodeNormalizer.CleanHierarchyKey(n.ProductName);
            string cleanUnit = BomCodeNormalizer.CleanHierarchyKey(n.UnitName);

            command.Parameters.AddWithValue("@order", string.IsNullOrWhiteSpace(cleanOrder) ? "Без заказа" : cleanOrder);
            command.Parameters.AddWithValue("@product", string.IsNullOrWhiteSpace(cleanProduct) ? "Без категории" : cleanProduct);
            command.Parameters.AddWithValue("@unit", string.IsNullOrWhiteSpace(cleanUnit) ? "Общий узел" : cleanUnit);
            command.Parameters.AddWithValue("@seconds", n.PlasmaCuttingSeconds);
            command.ExecuteNonQuery();
        }
    }

    internal int SavePlanEntryDirect(PlanEntry entry)
    {
        using (var connection = CreateConnection())
        {
            var command = connection.CreateCommand();
            command.CommandText = @"
                INSERT INTO PlannedTasks (
                    OrderName, ProductName, UnitName, PlannedDate, SheetFormat, IsUrgent, Comment,
                    ManualNormSeconds, TargetThickness, TargetSteelGrade, IsNormalPlan
                )
                VALUES (
                    @order, @product, @unit, @date, @sheet, @urgent, @comment,
                    @manualNorm, @targetTh, @targetSteel, @isNormal
                )
                RETURNING Id;";

            command.Parameters.AddWithValue("@order", BomCodeNormalizer.CleanHierarchyKey(entry.OrderName));
            command.Parameters.AddWithValue("@product", BomCodeNormalizer.CleanHierarchyKey(entry.ProductName));
            command.Parameters.AddWithValue("@unit", string.IsNullOrWhiteSpace(entry.UnitName) ? "Весь узел" : BomCodeNormalizer.CleanHierarchyKey(entry.UnitName));
            command.Parameters.AddWithValue("@date", entry.PlannedDate.ToString("yyyy-MM-dd"));
            command.Parameters.AddWithValue("@sheet", entry.SheetFormat);
            command.Parameters.AddWithValue("@urgent", entry.IsUrgent ? 1 : 0);
            command.Parameters.AddWithValue("@comment", entry.Comment);
            command.Parameters.AddWithValue("@manualNorm", (object?)entry.ManualNormSeconds ?? DBNull.Value);
            command.Parameters.AddWithValue("@targetTh", (object?)entry.TargetThickness ?? DBNull.Value);
            command.Parameters.AddWithValue("@targetSteel", string.IsNullOrWhiteSpace(entry.TargetSteelGrade) ? DBNull.Value : entry.TargetSteelGrade.Trim());
            command.Parameters.AddWithValue("@isNormal", entry.IsNormalPlan ? 1 : 0);

            long newId = (long)command.ExecuteScalar()!;
            NotifyDatabaseUpdated("plannedtasks");
            return (int)newId;
        }
    }

    internal void SaveCuttingProgramsForTaskDirect(int taskId, string orderName, string productName, string unitName)
    {
        using (var connection = CreateConnection())
        {
            var command = connection.CreateCommand();
            command.CommandText = @"
                SELECT SteelGrade, Thickness, DrawingNumber, Length, Quantity
                FROM Details
                WHERE OrderName = @order
                AND (@product = 'Все изделия' OR ProductName = @product)
                AND (@unit = 'Весь узел' OR UnitName = @unit);";

            command.Parameters.AddWithValue("@order", orderName);
            command.Parameters.AddWithValue("@product", productName);
            command.Parameters.AddWithValue("@unit", unitName);

            var programsToInsert = new List<(string Material, double Thickness, string Cipher, double Length, double Width, string Code, int Qty)>();

            using (var reader = command.ExecuteReader())
            {
                int codeIndex = 1;
                while (reader.Read())
                {
                    string steel = reader.IsDBNull(0) ? "Ст3" : reader.GetString(0);
                    double thickness = reader.IsDBNull(1) ? 4.0 : reader.GetDouble(1);
                    string cipher = reader.IsDBNull(2) ? "ДЕТ-01" : reader.GetString(2);
                    double length = reader.IsDBNull(3) ? 1000 : reader.GetDouble(3);
                    int qty = reader.IsDBNull(4) ? 1 : reader.GetInt32(4);

                    programsToInsert.Add((
                        Material: steel,
                        Thickness: thickness,
                        Cipher: cipher,
                        Length: length,
                        Width: 500,
                        Code: $"NC-{taskId:D3}-{codeIndex++:D2}",
                        Qty: qty
                    ));
                }
            }

            if (programsToInsert.Count == 0)
            {
                programsToInsert.Add(("09Г2С", 4.0, "ПЛ-01-4мм", 1200, 600, $"NC-{taskId:D3}-01", 12));
                programsToInsert.Add(("Ст3", 8.0, "ПЛ-02-8мм", 850, 400, $"NC-{taskId:D3}-02", 4));
                programsToInsert.Add(("Ст3", 8.0, "ПЛ-03-8мм", 500, 300, $"NC-{taskId:D3}-03", 8));
            }

            using (var transaction = connection.BeginTransaction())
            {
                foreach (var item in programsToInsert)
                {
                    var insertCmd = connection.CreateCommand();
                    insertCmd.Transaction = transaction;
                    insertCmd.CommandText = @"
                        INSERT INTO CuttingPrograms (TaskId, Material, Thickness, Cipher, Length, Width, ProgramCode, Quantity, IsReady)
                        VALUES (@taskId, @mat, @thick, @cipher, @len, @width, @code, @qty, 0);";

                    insertCmd.Parameters.AddWithValue("@taskId", taskId);
                    insertCmd.Parameters.AddWithValue("@mat", item.Material);
                    insertCmd.Parameters.AddWithValue("@thick", item.Thickness);
                    insertCmd.Parameters.AddWithValue("@cipher", item.Cipher);
                    insertCmd.Parameters.AddWithValue("@len", item.Length);
                    insertCmd.Parameters.AddWithValue("@width", item.Width);
                    insertCmd.Parameters.AddWithValue("@code", item.Code);
                    insertCmd.Parameters.AddWithValue("@qty", item.Qty);

                    insertCmd.ExecuteNonQuery();
                }
                transaction.Commit();
            }
        }
    }

    // ------------------------------------------------------------------
    //  ЧТЕНИЕ: при отсутствии связи возвращают локальный кэш последнего
    //  успешного запроса, чтобы интерфейс продолжал работать оффлайн.
    // ------------------------------------------------------------------

    public List<StatementItem> GetStatementTreeFromDb()
    {
        try
        {
            var result = ReadStatementTreeDirect();
            OfflineSyncService.SetOnline(true);
            _ = Task.Run(() => OfflineSyncService.SaveSnapshot("statement_tree", result));
            return result;
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            OfflineSyncService.MarkOffline();
            return OfflineSyncService.LoadSnapshot<List<StatementItem>>("statement_tree")
                   ?? new List<StatementItem>();
        }
    }

    /// <summary>
    /// Облегчённое 3-уровневое дерево (Папка -> Ведомость -> Сборочная единица) специально для вкладки "План":
    /// агрегирует и группирует сразу в PostgreSQL без выкачивания тысяч строк отдельных деталей и содержит
    /// уже рассчитанную оценку времени резки на случай отсутствия записи в UnitLaborNorms.
    /// </summary>
    public List<StatementItem> GetPlanHierarchySummaryFromDb()
    {
        try
        {
            var result = ReadPlanHierarchySummaryDirect();
            OfflineSyncService.SetOnline(true);
            _ = Task.Run(() => OfflineSyncService.SaveSnapshot("plan_hierarchy_summary", result));
            return result;
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            OfflineSyncService.MarkOffline();
            return OfflineSyncService.LoadSnapshot<List<StatementItem>>("plan_hierarchy_summary")
                   ?? OfflineSyncService.LoadSnapshot<List<StatementItem>>("statement_tree")
                   ?? new List<StatementItem>();
        }
    }

    public ObservableCollection<PlanTreeNode> GetPlanTreeFromDb()
    {
        try
        {
            var result = ReadPlanTreeDirect();
            OfflineSyncService.SetOnline(true);
            _ = Task.Run(() => OfflineSyncService.SaveSnapshot("plan_tree", result));
            return result;
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            OfflineSyncService.MarkOffline();
            var cached = OfflineSyncService.LoadSnapshot<List<PlanTreeNode>>("plan_tree");
            return cached != null
                ? new ObservableCollection<PlanTreeNode>(cached)
                : new ObservableCollection<PlanTreeNode>();
        }
    }

    public ObservableCollection<DashboardOrderItem> GetDashboardDataForDate(DateTime date)
    {
        try
        {
            var result = ReadDashboardDirect(date);
            OfflineSyncService.SetOnline(true);
            OfflineSyncService.SaveSnapshot("dashboard_last", result);
            return result;
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            OfflineSyncService.MarkOffline();
            var cached = OfflineSyncService.LoadSnapshot<List<DashboardOrderItem>>("dashboard_last");
            return cached != null
                ? new ObservableCollection<DashboardOrderItem>(cached)
                : new ObservableCollection<DashboardOrderItem>();
        }
    }

    /// <summary>
    /// Норма времени на плазменную резку узла (из листа "Трудоёмкость" ведомости), для
    /// шкалы заполнения в календаре плана. null, если для узла норма не сохранена (ведомость
    /// без листа "Трудоёмкость" либо узел ещё не импортирован).
    /// </summary>
    public TimeSpan? GetPlasmaCuttingTime(string orderName, string productName, string unitName)
    {
        try
        {
            string cOrd = BomCodeNormalizer.CleanHierarchyKey(orderName);
            string cProd = BomCodeNormalizer.CleanHierarchyKey(productName);
            string cUnit = BomCodeNormalizer.CleanHierarchyKey(unitName);

            using var connection = CreateConnection();
            var command = connection.CreateCommand();
            if (string.IsNullOrEmpty(cUnit) || string.Equals(cUnit, "Весь узел", StringComparison.OrdinalIgnoreCase))
            {
                command.CommandText = @"
                    SELECT SUM(PlasmaCuttingSeconds)
                    FROM UnitLaborNorms
                    WHERE OrderName = @order AND ProductName = @product;";
                command.Parameters.AddWithValue("@order", cOrd);
                command.Parameters.AddWithValue("@product", cProd);
            }
            else
            {
                command.CommandText = @"
                    SELECT PlasmaCuttingSeconds
                    FROM UnitLaborNorms
                    WHERE OrderName = @order AND ProductName = @product AND UnitName = @unit
                    LIMIT 1;";
                command.Parameters.AddWithValue("@order", cOrd);
                command.Parameters.AddWithValue("@product", cProd);
                command.Parameters.AddWithValue("@unit", cUnit);
            }

            var result = command.ExecuteScalar();
            if (result is double seconds && seconds > 0)
                return TimeSpan.FromSeconds(seconds);

            double estimated = EstimateCuttingSecondsFromDetails(connection, cOrd, cProd, cUnit);
            return estimated > 0 ? TimeSpan.FromSeconds(estimated) : null;
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            return null;
        }
    }

    private static double EstimateCuttingSecondsFromDetails(
        NpgsqlConnection connection,
        string orderName,
        string productName,
        string unitName,
        double? targetThickness = null,
        string? targetSteelGrade = null)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = @"
            SELECT COALESCE(Length, 0), COALESCE(Quantity, 1), COALESCE(Thickness, 4), COALESCE(SteelGrade, '')
            FROM Details
            WHERE OrderName = @order
              AND (@product = '' OR @product = 'Все изделия' OR ProductName = @product)
              AND (@unit = '' OR @unit = 'Весь узел' OR UnitName = @unit)
              AND (@hasTh = FALSE OR ABS(COALESCE(Thickness, 0) - @th) <= 0.05)
              AND (@steel = '' OR TRIM(COALESCE(SteelGrade, '')) = @steel)
              AND (DetailType = 'Плазма' OR DetailType = 'Лист' OR DetailType IS NULL);";
        cmd.Parameters.AddWithValue("@order", orderName ?? "");
        cmd.Parameters.AddWithValue("@product", productName ?? "");
        cmd.Parameters.AddWithValue("@unit", unitName ?? "");
        cmd.Parameters.AddWithValue("@hasTh", targetThickness.HasValue && targetThickness.Value > 0);
        cmd.Parameters.AddWithValue("@th", targetThickness ?? 0.0);
        cmd.Parameters.AddWithValue("@steel", (targetSteelGrade ?? "").Trim());

        double totalSec = 0;
        int rowCount = 0;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            rowCount++;
            double lenMm = Math.Max(200.0, r.GetDouble(0));
            int qty = Math.Max(1, r.GetInt32(1));
            double thick = r.GetDouble(2);
            double speedMmPerMin = thick <= 3 ? 3200 : (thick <= 8 ? 2000 : (thick <= 16 ? 1100 : 650));
            double pierceSec = thick <= 4 ? 1.5 : (thick <= 12 ? 3.5 : 7.0);
            totalSec += qty * ((lenMm / speedMmPerMin) * 60.0 + pierceSec + 4.0);
        }

        if (rowCount == 0) return 0;
        // Минимум 15 минут на узел с деталями, чтобы плитка была заметна на таймлайне
        return Math.Max(900.0, totalSec);
    }

    /// <summary>
    /// Поиск детали для срочной дорезки — прямо по уже импортированной ведомости (Details),
    /// по названию или номеру чертежа. Возвращает марку стали/толщину/суммарную длину реза —
    /// этого достаточно, чтобы прикинуть время резки по CncCuttingNorms, не вводя ничего
    /// заново вручную.
    /// </summary>
    public List<DetailSearchResult> SearchDetails(string query, int limit = 25)
    {
        try
        {
            using var connection = CreateConnection();
            var cmd = connection.CreateCommand();
            cmd.CommandText = @"
                SELECT DrawingNumber, Name, SteelGrade, Thickness, Length, OrderName, ProductName, UnitName
                FROM Details
                WHERE (@q = '' OR Name ILIKE '%' || @q || '%' OR DrawingNumber ILIKE '%' || @q || '%')
                ORDER BY Name
                LIMIT @limit;";
            cmd.Parameters.AddWithValue("@q", query ?? "");
            cmd.Parameters.AddWithValue("@limit", limit);

            var result = new List<DetailSearchResult>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                result.Add(new DetailSearchResult
                {
                    DrawingNumber = reader.IsDBNull(0) ? "" : reader.GetString(0),
                    Name = reader.IsDBNull(1) ? "" : reader.GetString(1),
                    SteelGrade = reader.IsDBNull(2) ? "" : reader.GetString(2),
                    Thickness = reader.IsDBNull(3) ? 0 : reader.GetDouble(3),
                    LengthMm = reader.IsDBNull(4) ? 0 : reader.GetDouble(4),
                    OrderName = reader.IsDBNull(5) ? "" : reader.GetString(5),
                    ProductName = reader.IsDBNull(6) ? "" : reader.GetString(6),
                    UnitName = reader.IsDBNull(7) ? "" : reader.GetString(7)
                });
            }
            return result;
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            return new List<DetailSearchResult>();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[План] SearchDetails: ошибка запроса — {ex}");
            Console.Error.WriteLine($"[План] SearchDetails: ошибка запроса — {ex}");
            return new List<DetailSearchResult>();
        }
    }

    /// <summary>
    /// Марка стали в Details записана НЕ чистым обозначением, а составной строкой вида
    /// "Лист г/к 4мм,09Г2С" (формат листа + толщина + марка через запятую) — так она пришла
    /// из ведомости. Искать по такой строке в CncCuttingNorms напрямую бессмысленно, там марка
    /// хранится чисто ("09Г2С"). Ищем среди уже известных в CncCuttingNorms марок ту, что
    /// целиком входит в эту составную строку — и если совпадений несколько (напр. "Сталь2" внутри
    /// "Сталь20"), берём самое длинное, чтобы не промахнуться на более короткой подстроке.
    /// Возвращает null, если ни одна известная марка не нашлась — тогда время придётся вписать
    /// вручную, ничего не подставляя наугад.
    /// </summary>
    public string? NormalizeSteelGradeForCncNorms(string rawSteelGrade)
    {
        if (string.IsNullOrWhiteSpace(rawSteelGrade)) return null;

        try
        {
            using var connection = CreateConnection();
            var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT DISTINCT SteelGrade FROM CncCuttingNorms;";

            var grades = new List<string>();
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read()) grades.Add(reader.GetString(0));
            }

            string raw = rawSteelGrade.Trim();
            return grades
                .Where(g => raw.IndexOf(g, StringComparison.OrdinalIgnoreCase) >= 0)
                .OrderByDescending(g => g.Length)
                .FirstOrDefault();
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            return null;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[План] NormalizeSteelGradeForCncNorms: ошибка запроса — {ex}");
            Console.Error.WriteLine($"[План] NormalizeSteelGradeForCncNorms: ошибка запроса — {ex}");
            return null;
        }
    }

    /// <summary>
    /// Варианты нормы резки для марки стали и толщины — из CncCuttingNorms (заводская база
    /// АДЖАН). Может вернуть НЕСКОЛЬКО вариантов (разный ток/газ) для одной и той же толщины —
    /// какой из них реально стоит на станке сейчас, решает технолог при постановке дорезки, а
    /// не автоматика (см. CncNormOption). Если точной толщины нет вообще, возвращает ближайшие
    /// найденные (IsExactThickness = false), чтобы не оставлять технолога совсем без ориентира.
    /// </summary>
    public List<CncNormOption> GetCncNormOptions(string steelGrade, double thicknessMm)
    {
        try
        {
            using var connection = CreateConnection();
            var cmd = connection.CreateCommand();
            cmd.CommandText = @"
                SELECT AmpMode, ThicknessMm, CuttingSpeedMmPerMin, PiercingTimeSec
                FROM CncCuttingNorms
                WHERE SteelGrade = @grade
                ORDER BY ABS(ThicknessMm - @thickness), AmpMode;";
            cmd.Parameters.AddWithValue("@grade", steelGrade ?? "");
            cmd.Parameters.AddWithValue("@thickness", thicknessMm);

            var all = new List<(string Amp, double Thickness, double Speed, double Pierce)>();
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    all.Add((reader.GetString(0), reader.GetDouble(1), reader.GetDouble(2), reader.GetDouble(3)));
                }
            }

            if (all.Count == 0) return new List<CncNormOption>();

            const double epsilonMm = 0.05;
            double closestThickness = all.Min(r => Math.Abs(r.Thickness - thicknessMm));
            bool hasExact = closestThickness <= epsilonMm;

            return all
                .Where(r => hasExact ? Math.Abs(r.Thickness - thicknessMm) <= epsilonMm
                                      : Math.Abs(r.Thickness - thicknessMm) <= closestThickness + epsilonMm)
                .Select(r => new CncNormOption
                {
                    AmpMode = r.Amp,
                    ThicknessMm = r.Thickness,
                    CuttingSpeedMmPerMin = r.Speed,
                    PiercingTimeSec = r.Pierce,
                    IsExactThickness = hasExact
                })
                .ToList();
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            return new List<CncNormOption>();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[План] GetCncNormOptions: ошибка запроса — {ex}");
            Console.Error.WriteLine($"[План] GetCncNormOptions: ошибка запроса — {ex}");
            return new List<CncNormOption>();
        }
    }

    /// <summary>Норма трудоёмкости резки уже СУЩЕСТВУЮЩЕГО задания по его TaskId (та же норма,
    /// что и GetPlasmaCuttingTime по Заказ/Изделие/Узел, только не нужно заново знать эти три
    /// строки — просто джойн PlannedTasks к UnitLaborNorms по Id). Используется при
    /// растягивании плитки: сжать/растянуть НА ЭТОТ день можно не только в пределах вместимости
    /// дня, но и в пределах того, что реально осталось резать по норме ВСЕГО задания (норма
    /// минус уже расписанное на другие дни) — иначе можно было бы растянуть плитку с фиксированным
    /// временем резки сильнее, чем у неё есть работы, просто потому что в дне есть свободное место.</summary>
    public TimeSpan? GetTaskLaborNorm(int taskId)
    {
        try
        {
            using var connection = CreateConnection();
            var cmd = connection.CreateCommand();
            cmd.CommandText = @"
                SELECT
                    pt.OrderName,
                    pt.ProductName,
                    pt.UnitName,
                    pt.ManualNormSeconds,
                    CASE
                        WHEN pt.UnitName IS NULL OR pt.UnitName = '' OR pt.UnitName = 'Весь узел' THEN
                            (SELECT SUM(u2.PlasmaCuttingSeconds) FROM UnitLaborNorms u2
                             WHERE u2.OrderName = pt.OrderName AND u2.ProductName = pt.ProductName)
                        ELSE
                            uln.PlasmaCuttingSeconds
                    END AS NormSec,
                    pt.TargetThickness,
                    pt.TargetSteelGrade
                FROM PlannedTasks pt
                LEFT JOIN UnitLaborNorms uln
                    ON uln.OrderName = pt.OrderName AND uln.ProductName = pt.ProductName AND uln.UnitName = pt.UnitName
                WHERE pt.Id = @id
                LIMIT 1;";
            cmd.Parameters.AddWithValue("@id", taskId);

            string ord = "", prod = "", unit = "";
            double? manualSec = null;
            double? normSec = null;
            double? targetTh = null;
            string? targetSteel = null;
            bool found = false;

            using (var r = cmd.ExecuteReader())
            {
                if (r.Read())
                {
                    found = true;
                    ord = r.IsDBNull(0) ? "" : r.GetString(0);
                    prod = r.IsDBNull(1) ? "" : r.GetString(1);
                    unit = r.IsDBNull(2) ? "" : r.GetString(2);
                    manualSec = r.IsDBNull(3) ? null : r.GetDouble(3);
                    normSec = r.IsDBNull(4) ? null : r.GetDouble(4);
                    targetTh = r.IsDBNull(5) ? null : r.GetDouble(5);
                    targetSteel = r.IsDBNull(6) ? null : r.GetString(6);
                }
            }

            if (!found) return null;
            // Приоритет ManualNormSeconds: для полистовых/добирающих заданий и срочной дорезки
            // именно в ManualNormSeconds лежит точная доля времени конкретных листов, а не всего узла!
            double effective = manualSec ?? normSec ?? 0;
            if (effective > 0) return TimeSpan.FromSeconds(effective);

            double estimated = EstimateCuttingSecondsFromDetails(connection, ord, prod, unit, targetTh, targetSteel);
            return estimated > 0 ? TimeSpan.FromSeconds(estimated) : null;
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            return null;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[План] GetTaskLaborNorm: ошибка запроса — {ex}");
            Console.Error.WriteLine($"[План] GetTaskLaborNorm: ошибка запроса — {ex}");
            return null;
        }
    }

    // ------------------------------------------------------------------
    //  Разбивка задания по дням (гибкая — любое число дней, любые пропорции)
    // ------------------------------------------------------------------

    /// <summary>Полностью заменяет распределение задания по дням заданным списком
    /// (дата, выделенное время). Ничего не навязывает по числу дней или пропорциям —
    /// список формирует вызывающая сторона (например, PlanSplitService.EvenSplit для
    /// равномерного распределения, либо руками — под будущий drag&amp;drop в календаре).</summary>
    public bool SetTaskSegments(int taskId, List<(DateTime Date, TimeSpan Duration)> segments)
    {
        if (OfflineSyncService.IsOnline)
        {
            try
            {
                SetTaskSegmentsDirect(taskId, segments);
                OfflineSyncService.SetOnline(true);
                return true;
            }
            catch (Exception ex) when (IsConnectionError(ex))
            {
                OfflineSyncService.MarkOffline();
            }
        }
        // Разбивка — это правка уже существующего задания, а не первичная запись,
        // поэтому в офлайн-очередь пока не ставим: при отсутствии связи ПДО увидит
        // явное сообщение и сможет повторить действие, когда сеть вернётся.
        return false;
    }

    internal void SetTaskSegmentsDirect(int taskId, List<(DateTime Date, TimeSpan Duration)> segments)
    {
        using var connection = CreateConnection();
        using var transaction = connection.BeginTransaction();

        // Сохраняем прежний SortOrder для тех дат, на которых у этого задания УЖЕ стояла плитка —
        // чтобы при растягивании/сжатии утренней плитки она не перепрыгивала в конец дня!
        var existingSortOrders = new Dictionary<string, int>(StringComparer.Ordinal);
        using (var prevCmd = connection.CreateCommand())
        {
            prevCmd.Transaction = transaction;
            prevCmd.CommandText = "SELECT PlannedDate, SortOrder FROM PlanTaskSegments WHERE TaskId = @taskId;";
            prevCmd.Parameters.AddWithValue("@taskId", taskId);
            using var pr = prevCmd.ExecuteReader();
            while (pr.Read())
            {
                existingSortOrders[pr.GetString(0)] = Convert.ToInt32(pr.GetValue(1));
            }
        }

        var del = connection.CreateCommand();
        del.Transaction = transaction;
        del.CommandText = "DELETE FROM PlanTaskSegments WHERE TaskId = @taskId;";
        del.Parameters.AddWithValue("@taskId", taskId);
        del.ExecuteNonQuery();

        foreach (var seg in segments)
        {
            if (seg.Duration.TotalSeconds <= 0.5)
                continue;

            string dateStr = seg.Date.ToString("yyyy-MM-dd");
            int sortOrder;
            if (!existingSortOrders.TryGetValue(dateStr, out sortOrder))
            {
                var maxOrderCmd = connection.CreateCommand();
                maxOrderCmd.Transaction = transaction;
                maxOrderCmd.CommandText = "SELECT COALESCE(MAX(SortOrder), -1) FROM PlanTaskSegments WHERE PlannedDate = @date;";
                maxOrderCmd.Parameters.AddWithValue("@date", dateStr);
                sortOrder = Convert.ToInt32(maxOrderCmd.ExecuteScalar()) + 1;
            }

            var ins = connection.CreateCommand();
            ins.Transaction = transaction;
            ins.CommandText = @"
                INSERT INTO PlanTaskSegments (TaskId, PlannedDate, AllocatedSeconds, SortOrder)
                VALUES (@taskId, @date, @seconds, @order);";
            ins.Parameters.AddWithValue("@taskId", taskId);
            ins.Parameters.AddWithValue("@date", dateStr);
            ins.Parameters.AddWithValue("@seconds", seg.Duration.TotalSeconds);
            ins.Parameters.AddWithValue("@order", sortOrder);
            ins.ExecuteNonQuery();
        }

        var validSegments = segments.Where(s => s.Duration.TotalSeconds > 0.5).ToList();
        if (validSegments.Count > 0)
        {
            string minDate = validSegments.Min(s => s.Date).ToString("yyyy-MM-dd");
            var upd = connection.CreateCommand();
            upd.Transaction = transaction;
            upd.CommandText = "UPDATE PlannedTasks SET PlannedDate = @date WHERE Id = @taskId;";
            upd.Parameters.AddWithValue("@date", minDate);
            upd.Parameters.AddWithValue("@taskId", taskId);
            upd.ExecuteNonQuery();
        }

        transaction.Commit();
        NotifyDatabaseUpdated("plantasksegments");
        NotifyDatabaseUpdated("plannedtasks");
    }

    /// <summary>Текущая разбивка задания по дням. Пустой список = задание ещё не растянуто
    /// (стоит целиком на своей PlannedDate).</summary>
    public List<(DateTime Date, TimeSpan Duration)> GetTaskSegments(int taskId)
    {
        try
        {
            using var connection = CreateConnection();
            var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT PlannedDate, AllocatedSeconds FROM PlanTaskSegments WHERE TaskId = @taskId ORDER BY PlannedDate;";
            cmd.Parameters.AddWithValue("@taskId", taskId);

            var result = new List<(DateTime, TimeSpan)>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                DateTime.TryParse(reader.GetString(0), out var date);
                result.Add((date, TimeSpan.FromSeconds(reader.GetDouble(1))));
            }
            return result;
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            return new List<(DateTime, TimeSpan)>();
        }
    }

    /// <summary>
    /// Загружает всё видимое окно таймлайна (Shift2Enabled + все сегменты + нормы и суммарно занятое
    /// по всем дням для каждого задания) за ОДНО соединение с PostgreSQL вместо десятков N+1 запросов.
    /// </summary>
    public TimelineWindowSnapshot GetTimelineWindowSnapshot(DateTime startDate, int dayCount)
    {
        var snapshot = new TimelineWindowSnapshot();
        if (dayCount <= 0) return snapshot;

        string fromStr = startDate.ToString("yyyy-MM-dd");
        string toStr = startDate.AddDays(dayCount - 1).ToString("yyyy-MM-dd");

        try
        {
            using var connection = CreateConnection();

            using (var shiftCmd = connection.CreateCommand())
            {
                shiftCmd.CommandText = @"
                    SELECT PlannedDate
                    FROM PlanDaySettings
                    WHERE PlannedDate >= @from AND PlannedDate <= @to AND Shift2Enabled = 1;";
                shiftCmd.Parameters.AddWithValue("@from", fromStr);
                shiftCmd.Parameters.AddWithValue("@to", toStr);
                using var sr = shiftCmd.ExecuteReader();
                while (sr.Read())
                {
                    if (DateTime.TryParse(sr.GetString(0), out var d))
                        snapshot.Shift2Dates.Add(d.Date);
                }
            }

            var missingNormTasks = new List<(int TaskId, DateTime Date, string Order, string Product, string Unit, double? TargetTh, string? TargetSteel)>();

            using (var segCmd = connection.CreateCommand())
            {
                segCmd.CommandText = @"
                    SELECT
                        s.PlannedDate,
                        s.TaskId,
                        pt.OrderName,
                        pt.ProductName,
                        pt.UnitName,
                        s.AllocatedSeconds,
                        s.SortOrder,
                        pt.IsUrgent,
                        COALESCE(
                            pt.ManualNormSeconds,
                            CASE
                                WHEN pt.UnitName IS NULL OR pt.UnitName = '' OR pt.UnitName = 'Весь узел' THEN
                                    (SELECT SUM(u2.PlasmaCuttingSeconds) FROM UnitLaborNorms u2
                                     WHERE u2.OrderName = pt.OrderName AND u2.ProductName = pt.ProductName)
                                ELSE uln.PlasmaCuttingSeconds
                            END
                        ) AS NormSec,
                        COALESCE((SELECT SUM(s2.AllocatedSeconds) FROM PlanTaskSegments s2 WHERE s2.TaskId = s.TaskId), 0) AS TotalAllocSec,
                        pt.TargetThickness,
                        pt.TargetSteelGrade
                    FROM PlanTaskSegments s
                    JOIN PlannedTasks pt ON pt.Id = s.TaskId
                    LEFT JOIN UnitLaborNorms uln
                        ON uln.OrderName = pt.OrderName AND uln.ProductName = pt.ProductName AND uln.UnitName = pt.UnitName
                    WHERE s.PlannedDate >= @from AND s.PlannedDate <= @to
                    ORDER BY s.PlannedDate, s.SortOrder, s.Id;";
                segCmd.Parameters.AddWithValue("@from", fromStr);
                segCmd.Parameters.AddWithValue("@to", toStr);

                using var r = segCmd.ExecuteReader();
                while (r.Read())
                {
                    if (!DateTime.TryParse(r.GetString(0), out var segDate)) continue;
                    segDate = segDate.Date;

                    int taskId = Convert.ToInt32(r.GetValue(1));
                    string ord = r.GetString(2);
                    string prod = r.IsDBNull(3) ? "" : r.GetString(3);
                    string unit = r.IsDBNull(4) ? "" : r.GetString(4);
                    double allocSec = r.GetDouble(5);
                    int sortOrder = Convert.ToInt32(r.GetValue(6));
                    bool isUrgent = Convert.ToInt32(r.GetValue(7)) == 1;
                    double? normSec = r.IsDBNull(8) ? null : r.GetDouble(8);
                    double totalAllocSec = r.GetDouble(9);
                    double? targetTh = r.IsDBNull(10) ? null : r.GetDouble(10);
                    string? targetSteel = r.IsDBNull(11) ? null : r.GetString(11);

                    var info = new DaySegmentInfo
                    {
                        TaskId = taskId,
                        OrderName = ord,
                        ProductName = prod,
                        UnitName = unit,
                        Allocated = TimeSpan.FromSeconds(allocSec),
                        SortOrder = sortOrder,
                        IsUrgent = isUrgent,
                        NormSeconds = normSec,
                        TotalAllocatedAllDaysSeconds = totalAllocSec,
                        TargetThickness = targetTh,
                        TargetSteelGrade = targetSteel ?? ""
                    };

                    if (!snapshot.SegmentsByDate.TryGetValue(segDate, out var list))
                    {
                        list = new List<DaySegmentInfo>();
                        snapshot.SegmentsByDate[segDate] = list;
                    }
                    list.Add(info);

                    if (!normSec.HasValue || normSec.Value <= 0)
                        missingNormTasks.Add((taskId, segDate, ord, prod, unit, targetTh, targetSteel));
                }
            }

            // Для редких старых заданий без UnitLaborNorms/ManualNormSeconds досчитываем оценку по тем же соединению
            if (missingNormTasks.Count > 0)
            {
                var estimatedByTask = new Dictionary<int, double>();
                foreach (var m in missingNormTasks)
                {
                    if (!estimatedByTask.TryGetValue(m.TaskId, out double est))
                    {
                        est = EstimateCuttingSecondsFromDetails(connection, m.Order, m.Product, m.Unit, m.TargetTh, m.TargetSteel);
                        estimatedByTask[m.TaskId] = est;
                    }
                    if (est > 0 && snapshot.SegmentsByDate.TryGetValue(m.Date, out var list))
                    {
                        foreach (var s in list)
                        {
                            if (s.TaskId == m.TaskId)
                                s.NormSeconds = est;
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            OfflineSyncService.MarkOffline();
        }

        return snapshot;
    }

    /// <summary>Все плитки одного дня — по всем заказам, в порядке SortOrder (сверху вниз на
    /// шкале). На этом строится визуальный дневной таймлайн (DayColumnView).</summary>
    public List<DaySegmentInfo> GetDaySegments(DateTime date)
    {
        try
        {
            using var connection = CreateConnection();
            var cmd = connection.CreateCommand();
            cmd.CommandText = @"
                SELECT s.TaskId, pt.OrderName, pt.ProductName, pt.UnitName, s.AllocatedSeconds, s.SortOrder, pt.IsUrgent,
                       pt.TargetThickness, pt.TargetSteelGrade
                FROM PlanTaskSegments s
                JOIN PlannedTasks pt ON pt.Id = s.TaskId
                WHERE s.PlannedDate = @date
                ORDER BY s.SortOrder, s.Id;";
            cmd.Parameters.AddWithValue("@date", date.ToString("yyyy-MM-dd"));

            var result = new List<DaySegmentInfo>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                result.Add(new DaySegmentInfo
                {
                    TaskId = Convert.ToInt32(reader.GetValue(0)),
                    OrderName = reader.GetString(1),
                    ProductName = reader.IsDBNull(2) ? "" : reader.GetString(2),
                    UnitName = reader.IsDBNull(3) ? "" : reader.GetString(3),
                    Allocated = TimeSpan.FromSeconds(reader.GetDouble(4)),
                    SortOrder = Convert.ToInt32(reader.GetValue(5)),
                    IsUrgent = Convert.ToInt32(reader.GetValue(6)) == 1,
                    TargetThickness = reader.IsDBNull(7) ? null : reader.GetDouble(7),
                    TargetSteelGrade = reader.IsDBNull(8) ? "" : reader.GetString(8)
                });
            }
            return result;
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            return new List<DaySegmentInfo>();
        }
    }

    /// <summary>Перезаписывает порядок плиток дня целиком (после перетаскивания в UI).
    /// taskIdsInNewOrder — список TaskId в новом порядке сверху вниз.</summary>
    public void SetSegmentSortOrders(DateTime date, List<int> taskIdsInNewOrder)
    {
        try
        {
            using var connection = CreateConnection();
            using var transaction = connection.BeginTransaction();

            string dateStr = date.ToString("yyyy-MM-dd");
            for (int i = 0; i < taskIdsInNewOrder.Count; i++)
            {
                var cmd = connection.CreateCommand();
                cmd.Transaction = transaction;
                cmd.CommandText = "UPDATE PlanTaskSegments SET SortOrder = @order WHERE TaskId = @taskId AND PlannedDate = @date;";
                cmd.Parameters.AddWithValue("@order", i);
                cmd.Parameters.AddWithValue("@taskId", taskIdsInNewOrder[i]);
                cmd.Parameters.AddWithValue("@date", dateStr);
                cmd.ExecuteNonQuery();
            }

            transaction.Commit();
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            // Порядок плиток — второстепенная правка, при обрыве связи просто не сохраняем;
            // UI откатит визуальный порядок на следующем обновлении из БД.
        }
    }

    /// <summary>Разрешена ли вторая смена (17:00–22:00) на конкретный день. По умолчанию
    /// (нет строки в PlanDaySettings) — false: день режется ровно по 17:00.</summary>
    public bool GetShift2Enabled(DateTime date)
    {
        try
        {
            using var connection = CreateConnection();
            var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT Shift2Enabled FROM PlanDaySettings WHERE PlannedDate = @date;";
            cmd.Parameters.AddWithValue("@date", date.ToString("yyyy-MM-dd"));
            var result = cmd.ExecuteScalar();
            return result != null && result != DBNull.Value && Convert.ToInt32(result) == 1;
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            return false;
        }
    }

    /// <summary>Включает/выключает вторую смену для конкретного дня — кнопка на колонке
    /// календаря ("Вывести 2-ю смену"). Пока не нажата, добавить время после 17:00 на этот
    /// день нельзя — избыток остаётся недорезанным остатком в правой панели.</summary>
    public void SetShift2Enabled(DateTime date, bool enabled)
    {
        try
        {
            using var connection = CreateConnection();
            var cmd = connection.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO PlanDaySettings (PlannedDate, Shift2Enabled) VALUES (@date, @enabled)
                ON CONFLICT (PlannedDate) DO UPDATE SET Shift2Enabled = @enabled;";
            cmd.Parameters.AddWithValue("@date", date.ToString("yyyy-MM-dd"));
            cmd.Parameters.AddWithValue("@enabled", enabled ? 1 : 0);
            cmd.ExecuteNonQuery();
            NotifyDatabaseUpdated("plantasksegments");
            NotifyDatabaseUpdated("plannedtasks");
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            // Второстепенная настройка — при обрыве связи просто не сохраняем.
        }
    }

    /// <summary>Есть ли хоть одна запись плана на эту дату — нужен WorkTimeCalculator, чтобы
    /// решить, считать ли субботу/воскресенье рабочим днём: будни рабочие всегда, а выходной —
    /// только если на него реально что-то запланировано (ПДО перетащил плитку на календарь).
    /// Никакой отдельной галочки "рабочий выходной" заводить не пришлось — этот же факт уже
    /// виден по наличию плана. Статический метод (без экземпляра DatabaseService) — вызывается
    /// и из NestingRepository, у которого своего DatabaseService нет.</summary>
    public static bool HasPlanOnDateStatic(DateTime date)
    {
        try
        {
            using var connection = new NpgsqlConnection(ConnectionString);
            connection.Open();
            var cmd = connection.CreateCommand();
            cmd.CommandText = @"
                SELECT 1
                FROM PlannedTasks pt
                WHERE EXISTS (SELECT 1 FROM PlanTaskSegments s WHERE s.TaskId = pt.Id AND s.PlannedDate = @date)
                   OR (COALESCE(pt.IsNormalPlan, 1) = 1
                       AND NOT EXISTS (SELECT 1 FROM PlanTaskSegments s WHERE s.TaskId = pt.Id)
                       AND pt.PlannedDate = @date)
                LIMIT 1;";
            cmd.Parameters.AddWithValue("@date", date.ToString("yyyy-MM-dd"));
            return cmd.ExecuteScalar() != null;
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            return false;
        }
    }

    /// <summary>Статический двойник GetShift2Enabled — та же таблица/логика, но без экземпляра
    /// DatabaseService, для тех же внешних вызовов (WorkTimeCalculator из NestingRepository).</summary>
    public static bool GetShift2EnabledStatic(DateTime date)
    {
        try
        {
            using var connection = new NpgsqlConnection(ConnectionString);
            connection.Open();
            var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT Shift2Enabled FROM PlanDaySettings WHERE PlannedDate = @date;";
            cmd.Parameters.AddWithValue("@date", date.ToString("yyyy-MM-dd"));
            var result = cmd.ExecuteScalar();
            return result != null && result != DBNull.Value && Convert.ToInt32(result) == 1;
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            return false;
        }
    }

    /// <summary>
    /// Задания, у которых норма трудоёмкости (лист "Трудоёмкость") больше, чем сейчас реально
    /// расписано по дням (PlanTaskSegments) — то есть время где-то "обрезали" (сжали плитку,
    /// упёрлись в 17:00, перенесли на другой день не влезло целиком) и остаток ещё не пристроен
    /// никуда. Показываются в правой панели отдельным разделом "Недорезано" — их можно
    /// перетащить на любой день, как и обычную ещё не запланированную позицию.
    /// </summary>
    public List<LeftoverTaskInfo> GetLeftoverTasks()
    {
        try
        {
            using var connection = CreateConnection();
            var cmd = connection.CreateCommand();
            // LEFT JOIN (не JOIN) на UnitLaborNorms — у срочной дорезки нет строки в
            // ведомости, а значит и в UnitLaborNorms, но у нас есть введённая технологом
            // норма прямо на самом задании (PlannedTasks.ManualNormSeconds). COALESCE
            // берёт норму из ведомости, если она есть, иначе — введённую вручную; WHERE
            // отсекает задания, у которых нет вообще никакой нормы (им нечего показывать
            // как остаток — это старое поведение для заданий без "Трудоёмкости").
            cmd.CommandText = @"
                SELECT pt.Id, pt.OrderName, pt.ProductName, pt.UnitName,
                       COALESCE(
                           pt.ManualNormSeconds,
                           CASE
                               WHEN pt.UnitName IS NULL OR pt.UnitName = '' OR pt.UnitName = 'Весь узел' THEN
                                   (SELECT SUM(u2.PlasmaCuttingSeconds) FROM UnitLaborNorms u2
                                    WHERE u2.OrderName = pt.OrderName AND u2.ProductName = pt.ProductName)
                               ELSE uln.PlasmaCuttingSeconds
                           END
                       ) AS Norm,
                       COALESCE(SUM(s.AllocatedSeconds), 0) AS Allocated,
                       pt.TargetThickness,
                       pt.TargetSteelGrade
                FROM PlannedTasks pt
                LEFT JOIN UnitLaborNorms uln
                    ON uln.OrderName = pt.OrderName AND uln.ProductName = pt.ProductName AND uln.UnitName = pt.UnitName
                LEFT JOIN PlanTaskSegments s ON s.TaskId = pt.Id
                GROUP BY pt.Id, pt.OrderName, pt.ProductName, pt.UnitName, uln.PlasmaCuttingSeconds, pt.ManualNormSeconds,
                         pt.TargetThickness, pt.TargetSteelGrade;";

            var result = new List<LeftoverTaskInfo>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if (reader.IsDBNull(4)) continue;
                double norm = reader.GetDouble(4);
                double allocated = reader.GetDouble(5);
                if (norm <= allocated + 1.0) continue;

                result.Add(new LeftoverTaskInfo
                {
                    TaskId = Convert.ToInt32(reader.GetValue(0)),
                    OrderName = reader.GetString(1),
                    ProductName = reader.IsDBNull(2) ? "" : reader.GetString(2),
                    UnitName = reader.IsDBNull(3) ? "" : reader.GetString(3),
                    RemainingSeconds = norm - allocated,
                    TargetThickness = reader.IsDBNull(6) ? null : reader.GetDouble(6),
                    TargetSteelGrade = reader.IsDBNull(7) ? "" : reader.GetString(7)
                });
            }
            return result;
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            return new List<LeftoverTaskInfo>();
        }
        catch (Exception ex)
        {
            // Настоящая ошибка запроса (не обрыв связи) — раньше она пряталась под "оффлайн"
            // и остатки просто не показывались без единого следа. Теперь текст ошибки идёт
            // и в Debug-вывод (видно при отладке из Visual Studio), и в стандартный поток
            // ошибок консоли — чтобы при следующей жалобе можно было сразу увидеть причину,
            // а не гадать по описанию симптомов.
            System.Diagnostics.Debug.WriteLine($"[План] GetLeftoverTasks: ошибка запроса — {ex}");
            Console.Error.WriteLine($"[План] GetLeftoverTasks: ошибка запроса — {ex}");
            return new List<LeftoverTaskInfo>();
        }
    }

    /// <summary>Полностью удаляет плановое задание (каскадно удалит и все его
    /// PlanTaskSegments) — узел возвращается в правую панель как обычная незапланированная
    /// позиция. Используется, когда с дня убирают последний/единственный сегмент задания.</summary>
    public void DeletePlannedTask(int taskId)
    {
        try
        {
            using var connection = CreateConnection();
            var cmd = connection.CreateCommand();
            cmd.CommandText = "DELETE FROM PlannedTasks WHERE Id = @id;";
            cmd.Parameters.AddWithValue("@id", taskId);
            cmd.ExecuteNonQuery();
            NotifyDatabaseUpdated("plantasksegments");
            NotifyDatabaseUpdated("plannedtasks");
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            // Нет связи — задание останется висеть пустым (без сегментов) до следующей
            // успешной попытки; не критично, просто не покажет "полностью снятым" сразу.
        }
    }

    // ------------------------------------------------------------------
    //  Согласование «Вырезано без УП по старым раскроям» (ПДО/Админ -> Мастер)
    // ------------------------------------------------------------------

    public (string OrderName, string ProductName, string UnitName, double? TargetThickness, string TargetSteelGrade)? GetPlannedTaskInfo(int taskId)
    {
        if (taskId <= 0) return null;
        try
        {
            using var conn = CreateConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                SELECT OrderName, ProductName, UnitName, TargetThickness, TargetSteelGrade
                FROM PlannedTasks WHERE Id = @id LIMIT 1;";
            cmd.Parameters.AddWithValue("@id", taskId);
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return null;
            return (
                r.IsDBNull(0) ? "" : r.GetString(0),
                r.IsDBNull(1) ? "" : r.GetString(1),
                r.IsDBNull(2) ? "" : r.GetString(2),
                r.IsDBNull(3) ? null : r.GetDouble(3),
                r.IsDBNull(4) ? "" : r.GetString(4));
        }
        catch { return null; }
    }

    public long CreateManualCutRequest(
        string orderName,
        string productName,
        string unitName,
        double? targetThickness,
        string? targetSteelGrade,
        int? taskId,
        string comment,
        out string? error)
    {
        error = null;
        string cleanOrder = BomCodeNormalizer.CleanHierarchyKey(orderName);
        string cleanProd = BomCodeNormalizer.CleanHierarchyKey(productName);
        string cleanUnit = string.IsNullOrWhiteSpace(unitName) ? "Весь узел" : BomCodeNormalizer.CleanHierarchyKey(unitName);
        string cleanSteel = (targetSteelGrade ?? "").Trim();
        double? normTh = targetThickness.HasValue && targetThickness.Value > 0 ? Math.Round(targetThickness.Value, 2) : null;

        if (string.IsNullOrWhiteSpace(cleanOrder))
        {
            error = "Не указан заказ.";
            return -1;
        }

        try
        {
            InitializeDatabase();
            using var conn = CreateConnection();

            using (var dup = conn.CreateCommand())
            {
                dup.CommandText = @"
                    SELECT Status FROM manual_cut_approvals
                    WHERE OrderName = @o AND ProductName = @p AND UnitName = @u
                      AND ((@hasTh = FALSE AND TargetThickness IS NULL) OR (ABS(COALESCE(TargetThickness, 0) - @th) <= 0.05))
                      AND COALESCE(TRIM(TargetSteelGrade), '') = @st
                      AND Status IN ('Pending', 'Approved')
                    LIMIT 1;";
                dup.Parameters.AddWithValue("@o", cleanOrder);
                dup.Parameters.AddWithValue("@p", cleanProd);
                dup.Parameters.AddWithValue("@u", cleanUnit);
                dup.Parameters.AddWithValue("@hasTh", normTh.HasValue);
                dup.Parameters.AddWithValue("@th", normTh ?? 0.0);
                dup.Parameters.AddWithValue("@st", cleanSteel);
                var existing = dup.ExecuteScalar() as string;
                if (existing == "Pending")
                {
                    error = "Заявка по этой позиции уже отправлена и ожидает подтверждения мастера.";
                    return -1;
                }
                if (existing == "Approved")
                {
                    error = "Эта позиция уже подтверждена мастером как вырезанная без УП.";
                    return -1;
                }
            }

            string reqBy = UserService.CurrentUser?.FullName ?? Environment.UserName;
            using var ins = conn.CreateCommand();
            ins.CommandText = @"
                INSERT INTO manual_cut_approvals
                    (OrderName, ProductName, UnitName, TargetThickness, TargetSteelGrade, TaskId, Status, RequestedBy, RequestComment)
                VALUES
                    (@o, @p, @u, @th, @st, @tid, 'Pending', @by, @cmt)
                RETURNING Id;";
            ins.Parameters.AddWithValue("@o", cleanOrder);
            ins.Parameters.AddWithValue("@p", cleanProd);
            ins.Parameters.AddWithValue("@u", cleanUnit);
            ins.Parameters.AddWithValue("@th", (object?)normTh ?? DBNull.Value);
            ins.Parameters.AddWithValue("@st", string.IsNullOrEmpty(cleanSteel) ? (object)DBNull.Value : cleanSteel);
            ins.Parameters.AddWithValue("@tid", taskId.HasValue && taskId.Value > 0 ? (object)taskId.Value : DBNull.Value);
            ins.Parameters.AddWithValue("@by", reqBy);
            ins.Parameters.AddWithValue("@cmt", (comment ?? "").Trim());
            long id = Convert.ToInt64(ins.ExecuteScalar()!);

            NotifyDatabaseUpdated("manual_cut_approvals");
            AuditLogService.Log("План", "Заявка: вырезано без УП", $"{cleanOrder} → {cleanProd} → {cleanUnit}{FormatTargetSheetSuffix(normTh, cleanSteel)}. {comment}");
            NotificationService.Publish(
                new[] { "Master", "Admin" },
                "Мастер",
                "Новая заявка на подтверждение",
                $"{reqBy} отправил(а) «вырезано без УП»: {cleanOrder} → {cleanUnit}{FormatTargetSheetSuffix(normTh, cleanSteel)}",
                navigatePage: "Master",
                severity: "Action");
            return id;
        }
        catch (Exception ex)
        {
            error = "Ошибка записи заявки: " + ex.Message;
            return -1;
        }
    }

    public List<ManualCutApprovalModel> GetManualCutApprovals(string? statusFilter = null)
    {
        var list = new List<ManualCutApprovalModel>();
        try
        {
            InitializeDatabase();
            using var conn = CreateConnection();
            using var cmd = conn.CreateCommand();
            bool hasFilter = !string.IsNullOrWhiteSpace(statusFilter);
            cmd.CommandText = @"
                SELECT Id, OrderName, ProductName, UnitName, TargetThickness, TargetSteelGrade,
                       TaskId, Status, RequestedBy, RequestedAt, RequestComment,
                       ReviewedBy, ReviewedAt, ReviewComment
                FROM manual_cut_approvals
                WHERE (@hasFilter = FALSE OR Status = @st)
                ORDER BY RequestedAt DESC, Id DESC;";
            cmd.Parameters.AddWithValue("@hasFilter", hasFilter);
            cmd.Parameters.AddWithValue("@st", statusFilter ?? "");
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new ManualCutApprovalModel
                {
                    Id = r.GetInt64(0),
                    OrderName = r.IsDBNull(1) ? "" : r.GetString(1),
                    ProductName = r.IsDBNull(2) ? "" : r.GetString(2),
                    UnitName = r.IsDBNull(3) ? "" : r.GetString(3),
                    TargetThickness = r.IsDBNull(4) ? null : r.GetDouble(4),
                    TargetSteelGrade = r.IsDBNull(5) ? "" : r.GetString(5),
                    TaskId = r.IsDBNull(6) ? null : Convert.ToInt32(r.GetValue(6)),
                    Status = r.IsDBNull(7) ? "Pending" : r.GetString(7),
                    RequestedBy = r.IsDBNull(8) ? "" : r.GetString(8),
                    RequestedAt = r.GetDateTime(9),
                    RequestComment = r.IsDBNull(10) ? "" : r.GetString(10),
                    ReviewedBy = r.IsDBNull(11) ? "" : r.GetString(11),
                    ReviewedAt = r.IsDBNull(12) ? null : r.GetDateTime(12),
                    ReviewComment = r.IsDBNull(13) ? "" : r.GetString(13)
                });
            }
        }
        catch { }
        return list;
    }

    public bool ResolveManualCutApproval(long approvalId, bool approve, string reviewComment)
    {
        try
        {
            InitializeDatabase();
            string reviewer = UserService.CurrentUser?.FullName ?? Environment.UserName;
            string newStatus = approve ? "Approved" : "Rejected";
            string targetDesc = "";

            using var conn = CreateConnection();
            using var tx = conn.BeginTransaction();

            string ord = "", prod = "", unit = "", steel = "";
            double? th = null;
            int? tid = null;

            using (var sel = conn.CreateCommand())
            {
                sel.Transaction = tx;
                sel.CommandText = @"
                    SELECT OrderName, ProductName, UnitName, TargetThickness, TargetSteelGrade, TaskId
                    FROM manual_cut_approvals WHERE Id = @id LIMIT 1;";
                sel.Parameters.AddWithValue("@id", approvalId);
                using var r = sel.ExecuteReader();
                if (!r.Read()) return false;
                ord = r.IsDBNull(0) ? "" : r.GetString(0);
                prod = r.IsDBNull(1) ? "" : r.GetString(1);
                unit = r.IsDBNull(2) ? "" : r.GetString(2);
                th = r.IsDBNull(3) ? null : r.GetDouble(3);
                steel = r.IsDBNull(4) ? "" : r.GetString(4).Trim();
                tid = r.IsDBNull(5) ? null : Convert.ToInt32(r.GetValue(5));
            }

            targetDesc = $"{ord} → {prod} → {unit}{FormatTargetSheetSuffix(th, steel)}";

            using (var upd = conn.CreateCommand())
            {
                upd.Transaction = tx;
                upd.CommandText = @"
                    UPDATE manual_cut_approvals
                    SET Status = @st, ReviewedBy = @by, ReviewedAt = now(), ReviewComment = @cmt
                    WHERE Id = @id;";
                upd.Parameters.AddWithValue("@st", newStatus);
                upd.Parameters.AddWithValue("@by", reviewer);
                upd.Parameters.AddWithValue("@cmt", (reviewComment ?? "").Trim());
                upd.Parameters.AddWithValue("@id", approvalId);
                upd.ExecuteNonQuery();
            }

            if (approve)
            {
                // Удаляем активные задания из PlannedTasks (PlanTaskSegments удаляются каскадно)
                if (tid.HasValue && tid.Value > 0)
                {
                    using var delId = conn.CreateCommand();
                    delId.Transaction = tx;
                    delId.CommandText = "DELETE FROM PlannedTasks WHERE Id = @tid;";
                    delId.Parameters.AddWithValue("@tid", tid.Value);
                    delId.ExecuteNonQuery();
                }

                using (var delMatch = conn.CreateCommand())
                {
                    delMatch.Transaction = tx;
                    delMatch.CommandText = @"
                        DELETE FROM PlannedTasks
                        WHERE OrderName = @o AND ProductName = @p AND UnitName = @u
                          AND (@hasTh = FALSE OR (TargetThickness IS NOT NULL AND ABS(TargetThickness - @th) <= 0.05))
                          AND (@hasSt = FALSE OR COALESCE(TRIM(TargetSteelGrade), '') = @st);";
                    delMatch.Parameters.AddWithValue("@o", ord);
                    delMatch.Parameters.AddWithValue("@p", prod);
                    delMatch.Parameters.AddWithValue("@u", unit);
                    delMatch.Parameters.AddWithValue("@hasTh", th.HasValue && th.Value > 0);
                    delMatch.Parameters.AddWithValue("@th", th ?? 0.0);
                    delMatch.Parameters.AddWithValue("@hasSt", !string.IsNullOrEmpty(steel));
                    delMatch.Parameters.AddWithValue("@st", steel);
                    delMatch.ExecuteNonQuery();
                }

                // Снимаем возможную резервацию в «Учет УП»
                using (var delRes = conn.CreateCommand())
                {
                    delRes.Transaction = tx;
                    delRes.CommandText = @"
                        DELETE FROM sheet_reservations
                        WHERE OrderName = @o AND ProductName = @p AND COALESCE(UnitName, '') = @u
                          AND (@hasTh = FALSE OR TRIM(COALESCE(Thickness, '')) = @thStr);";
                    delRes.Parameters.AddWithValue("@o", ord);
                    delRes.Parameters.AddWithValue("@p", prod);
                    delRes.Parameters.AddWithValue("@u", unit == "Весь узел" ? "" : unit);
                    delRes.Parameters.AddWithValue("@hasTh", th.HasValue && th.Value > 0);
                    delRes.Parameters.AddWithValue("@thStr", th.HasValue ? th.Value.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) : "");
                    delRes.ExecuteNonQuery();
                }
            }

            tx.Commit();

            NotifyDatabaseUpdated("manual_cut_approvals");
            NotifyDatabaseUpdated("plannedtasks");
            NotifyDatabaseUpdated("plantasksegments");
            NotifyDatabaseUpdated("sheet_reservations");

            AuditLogService.Log("Мастер",
                approve ? "Подтверждено: вырезано без УП" : "Отклонено: вырезано без УП",
                $"{targetDesc}. Комментарий: {reviewComment}");
            NotificationService.Publish(
                new[] { "Pdo", "Technologist", "Admin" },
                "Мастер",
                approve ? "Мастер подтвердил вырезку без УП" : "Мастер отклонил заявку «без УП»",
                $"{reviewer}: {targetDesc}{(string.IsNullOrWhiteSpace(reviewComment) ? "" : $" ({reviewComment.Trim()})")}",
                navigatePage: "Plan",
                severity: approve ? "Success" : "Warning");
            return true;
        }
        catch
        {
            return false;
        }
    }

    // ------------------------------------------------------------------
    //  ЧТЕНИЕ: прямые запросы
    // ------------------------------------------------------------------

    private List<StatementItem> ReadStatementTreeDirect()
    {
        var rootNodes = new List<StatementItem>();

        using (var connection = new NpgsqlConnection(_connectionString))
        {
            connection.Open();

            using (var command = connection.CreateCommand())
            {
                command.CommandText = @"
                    SELECT DrawingNumber, Name, SteelGrade, Thickness, Dimensions, Quantity,
                        OrderName, ProductName, UnitName, DetailType, Profile, Length
                    FROM Details;";

                var orderNodes = new Dictionary<string, StatementItem>();
                var productNodes = new Dictionary<string, StatementItem>();
                var unitNodes = new Dictionary<string, StatementItem>();

                using (var reader = command.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        string drawing = reader.IsDBNull(0) ? "" : reader.GetString(0);
                        string name = reader.IsDBNull(1) ? "" : reader.GetString(1);
                        string steel = reader.IsDBNull(2) ? "" : reader.GetString(2);
                        double thickness = reader.IsDBNull(3) ? 0 : reader.GetDouble(3);
                        string dims = reader.IsDBNull(4) ? "" : reader.GetString(4);
                        int qty = reader.IsDBNull(5) ? 0 : reader.GetInt32(5);

                        string orderName = reader.IsDBNull(6) || string.IsNullOrWhiteSpace(reader.GetString(6)) ? "Заказ" : reader.GetString(6);
                        string productName = reader.IsDBNull(7) || string.IsNullOrWhiteSpace(reader.GetString(7)) ? "Без категории" : reader.GetString(7);
                        string unitName = reader.IsDBNull(8) || string.IsNullOrWhiteSpace(reader.GetString(8)) ? "Общий узел" : reader.GetString(8);

                        string detailType = reader.IsDBNull(9) ? "Лист" : reader.GetString(9);
                        string profile = reader.IsDBNull(10) ? "" : reader.GetString(10);
                        double length = reader.IsDBNull(11) ? 0 : reader.GetDouble(11);

                        var detail = new Detail
                        {
                            DrawingNumber = drawing,
                            Name = name,
                            SteelGrade = steel,
                            Thickness = thickness > 0 ? thickness : Detail.ParseThickness(steel, dims),
                            Dimensions = dims,
                            Quantity = qty,
                            DetailType = detailType,
                            Profile = profile,
                            Length = length,
                            AssemblyName = unitName
                        };

                        if (!orderNodes.TryGetValue(orderName, out var orderNode))
                        {
                            orderNode = new StatementItem
                            {
                                Title = orderName,
                                OrderName = orderName,
                                Icon = "📁",
                                IsGroup = true
                            };
                            orderNodes[orderName] = orderNode;
                            rootNodes.Add(orderNode);
                        }

                        string productKey = $"{orderName}_{productName}";
                        if (!productNodes.TryGetValue(productKey, out var productNode))
                        {
                            productNode = new StatementItem
                            {
                                Title = productName,
                                OrderName = orderName,
                                ProductName = productName,
                                Icon = "📋",
                                IsGroup = true
                            };
                            productNodes[productKey] = productNode;
                            orderNode.Children.Add(productNode);
                        }

                        string unitKey = $"{productKey}_{unitName}";
                        if (!unitNodes.TryGetValue(unitKey, out var unitNode))
                        {
                            unitNode = new StatementItem
                            {
                                Title = unitName,
                                OrderName = orderName,
                                ProductName = productName,
                                UnitName = unitName,
                                ProductGroupName = productName,
                                Icon = "🧩",
                                IsGroup = true
                            };
                            unitNodes[unitKey] = unitNode;
                            productNode.Children.Add(unitNode);
                        }

                        string itemIcon = detailType switch
                        {
                            "Труба" => "⭕",
                            "Швеллер" or "Профиль" => "📐",
                            "Плазма" => "🔥",
                            _ => "🔧"
                        };

                        string displayTitle = string.IsNullOrWhiteSpace(detail.DrawingNumber)
                            ? detail.Name
                            : $"[{detail.DrawingNumber}]  {detail.Name}";

                        double displayThickness = detail.Thickness;

                        unitNode.Children.Add(new StatementItem
                        {
                            Title = displayTitle,
                            Icon = itemIcon,
                            IsGroup = false,
                            OrderName = orderName,
                            ProductName = productName,
                            UnitName = unitName,
                            DrawingNumber = detail.DrawingNumber,
                            Thickness = displayThickness > 0 ? displayThickness.ToString() : "",
                            SteelGrade = detail.SteelGrade,
                            Quantity = detail.Quantity,
                            DetailType = detailType,
                            Profile = profile,
                            Length = length,
                            DetailData = detail,
                            ProductGroupName = productName
                        });
                    }
                }

                // Подтягиваем нормы трудоёмкости на каждую сборочную единицу 1-го уровня и суммируем вверх на ведомость и папку
                var laborCmd = connection.CreateCommand();
                laborCmd.CommandText = "SELECT OrderName, ProductName, UnitName, PlasmaCuttingSeconds FROM UnitLaborNorms;";
                using (var laborReader = laborCmd.ExecuteReader())
                {
                    while (laborReader.Read())
                    {
                        string orderName = laborReader.GetString(0);
                        string productName = laborReader.GetString(1);
                        string unitName = laborReader.GetString(2);
                        double seconds = laborReader.GetDouble(3);

                        string unitKey = $"{orderName}_{productName}_{unitName}";
                        if (unitNodes.TryGetValue(unitKey, out var unitNode))
                            unitNode.PlasmaCuttingTime = TimeSpan.FromSeconds(seconds);
                    }
                }

                foreach (var orderNode in rootNodes)
                {
                    double orderSec = 0;
                    foreach (var prodNode in orderNode.Children)
                    {
                        double prodSec = prodNode.Children
                            .Where(u => u.PlasmaCuttingTime.HasValue)
                            .Sum(u => u.PlasmaCuttingTime!.Value.TotalSeconds);
                        if (prodSec > 0)
                        {
                            prodNode.PlasmaCuttingTime = TimeSpan.FromSeconds(prodSec);
                            orderSec += prodSec;
                        }
                    }
                    if (orderSec > 0)
                        orderNode.PlasmaCuttingTime = TimeSpan.FromSeconds(orderSec);
                }
            }
        }

        return rootNodes;
    }

    private ObservableCollection<PlanTreeNode> ReadPlanTreeDirect()
    {
        var rootNodes = new ObservableCollection<PlanTreeNode>();

        using (var connection = CreateConnection())
        {
            // LEFT JOIN на PlanTaskSegments: если задание растянуто на несколько дней —
            // получаем ПО СТРОКЕ НА КАЖДЫЙ ДЕНЬ разбивки (и оно появится в дереве под каждой
            // датой, с указанием выделенных на неё часов). Если разбивки ещё нет — одна строка
            // с EffectiveDate = PlannedTasks.PlannedDate, как было раньше.
            var command = connection.CreateCommand();
            command.CommandText = @"
                SELECT pt.Id, pt.OrderName, pt.ProductName, pt.UnitName,
                       COALESCE(s.PlannedDate, pt.PlannedDate) AS EffectiveDate,
                       pt.SheetFormat, pt.IsUrgent, pt.Comment, s.AllocatedSeconds,
                       pt.TargetThickness, pt.TargetSteelGrade
                FROM PlannedTasks pt
                LEFT JOIN PlanTaskSegments s ON s.TaskId = pt.Id
                WHERE s.Id IS NOT NULL OR COALESCE(pt.IsNormalPlan, 1) = 1
                ORDER BY EffectiveDate DESC, pt.OrderName, pt.ProductName, pt.UnitName, pt.TargetThickness;";

            var rawRows = new List<(int TaskId, string OrderName, string ProductName, string UnitName, string PlannedDate, string SheetFormat, int IsUrgent, string Comment, double? AllocatedSeconds, double? TargetThickness, string TargetSteelGrade)>();

            using (var reader = command.ExecuteReader())
            {
                while (reader.Read())
                {
                    rawRows.Add((
                        Convert.ToInt32(reader.GetValue(0)),
                        reader.GetString(1),
                        reader.IsDBNull(2) ? "" : reader.GetString(2),
                        reader.IsDBNull(3) ? "" : reader.GetString(3),
                        reader.GetString(4),
                        reader.IsDBNull(5) ? "" : reader.GetString(5),
                        Convert.ToInt32(reader.GetValue(6)),
                        reader.IsDBNull(7) ? "" : reader.GetString(7),
                        reader.IsDBNull(8) ? (double?)null : reader.GetDouble(8),
                        reader.IsDBNull(9) ? (double?)null : reader.GetDouble(9),
                        reader.IsDBNull(10) ? "" : reader.GetString(10)
                    ));
                }
            }

            var dateGroups = rawRows.GroupBy(r => r.PlannedDate);

            foreach (var dateGroup in dateGroups)
            {
                var dateNode = new PlanTreeNode { Title = $"📅 {dateGroup.Key}", NodeType = "Date" };

                var orderGroups = dateGroup.GroupBy(r => r.OrderName);
                foreach (var orderGroup in orderGroups)
                {
                    var orderNode = new PlanTreeNode { Title = $"📁 Папка: {orderGroup.Key}", NodeType = "Order" };

                    var productGroups = orderGroup.GroupBy(r => r.ProductName);
                    foreach (var productGroup in productGroups)
                    {
                        var productNode = new PlanTreeNode { Title = $"📋 Ведомость: {productGroup.Key}", NodeType = "Product" };

                        foreach (var item in productGroup)
                        {
                            string urgentMark = item.IsUrgent == 1 ? "⚠️ [СРОЧНО] " : "";
                            string sheetScopeMark = FormatTargetSheetSuffix(item.TargetThickness, item.TargetSteelGrade);

                            string timeMark = "";
                            if (item.AllocatedSeconds.HasValue)
                            {
                                var allocated = TimeSpan.FromSeconds(item.AllocatedSeconds.Value);
                                timeMark = $" | {(int)allocated.TotalHours}ч {allocated.Minutes}м на этот день";
                            }

                            var unitNode = new PlanTreeNode
                            {
                                Title = $"🧩 Сборка: {item.UnitName}{sheetScopeMark} | {urgentMark}Формат: {item.SheetFormat}{timeMark}",
                                NodeType = "Unit",
                                TaskId = item.TaskId
                            };
                            productNode.Children.Add(unitNode);
                        }
                        orderNode.Children.Add(productNode);
                    }
                    dateNode.Children.Add(orderNode);
                }
                rootNodes.Add(dateNode);
            }
        }

        return rootNodes;
    }

    private ObservableCollection<DashboardOrderItem> ReadDashboardDirect(DateTime date)
    {
        var result = new ObservableCollection<DashboardOrderItem>();
        string dateSql = date.ToString("yyyy-MM-dd");

        using (var connection = CreateConnection())
        {
            var command = connection.CreateCommand();
            command.CommandText = @"
                SELECT Id, OrderName, ProductName, UnitName, Comment
                FROM PlannedTasks pt
                WHERE EXISTS (SELECT 1 FROM PlanTaskSegments s WHERE s.TaskId = pt.Id AND s.PlannedDate = @date)
                   OR (COALESCE(pt.IsNormalPlan, 1) = 1
                       AND NOT EXISTS (SELECT 1 FROM PlanTaskSegments s WHERE s.TaskId = pt.Id)
                       AND pt.PlannedDate = @date);";
            command.Parameters.AddWithValue("@date", dateSql);

            using (var reader = command.ExecuteReader())
            {
                while (reader.Read())
                {
                    int taskId = Convert.ToInt32(reader.GetValue(0));

                    var orderItem = new DashboardOrderItem
                    {
                        DateStr = date.ToString("dd.MM.yyyy"),
                        CustomerSolution = reader.GetString(1),
                        ProductTitle = reader.IsDBNull(2) ? "" : reader.GetString(2),
                        SerialNumber = reader.IsDBNull(3) ? "" : reader.GetString(3),
                        Quantity = 1,
                        Note = reader.IsDBNull(4) ? "" : reader.GetString(4),
                        IsExpanded = true
                    };

                    var rawPrograms = new List<CuttingProgramItem>();

                    var progCmd = connection.CreateCommand();
                    progCmd.CommandText = @"
                        SELECT Material, Thickness, Cipher, Length, Width, ProgramCode, Quantity, IsReady
                        FROM CuttingPrograms
                        WHERE TaskId = @taskId;";
                    progCmd.Parameters.AddWithValue("@taskId", taskId);

                    using (var progReader = progCmd.ExecuteReader())
                    {
                        while (progReader.Read())
                        {
                            rawPrograms.Add(new CuttingProgramItem
                            {
                                Material = progReader.GetString(0),
                                Thickness = progReader.IsDBNull(1) ? 0 : progReader.GetDouble(1),
                                Cipher = progReader.IsDBNull(2) ? "" : progReader.GetString(2),
                                Length = progReader.IsDBNull(3) ? 0 : progReader.GetDouble(3),
                                Width = progReader.IsDBNull(4) ? 0 : progReader.GetDouble(4),
                                ProgramCode = progReader.GetString(5),
                                Quantity = progReader.IsDBNull(6) ? 1 : progReader.GetInt32(6),
                                IsReady = progReader.GetInt32(7) == 1
                            });
                        }
                    }

                    var grouped = rawPrograms
                        .GroupBy(p => new { p.Material, p.Thickness })
                        .OrderBy(g => g.Key.Thickness);

                    foreach (var group in grouped)
                    {
                        var groupModel = new ThicknessGroupModel
                        {
                            Material = group.Key.Material,
                            Thickness = group.Key.Thickness
                        };

                        foreach (var prog in group)
                        {
                            groupModel.Items.Add(prog);
                        }

                        orderItem.ThicknessGroups.Add(groupModel);
                    }

                    result.Add(orderItem);
                }
            }
        }

        return result;
    }

    public ObservableCollection<StatementItem> GetTechnologistPlanTree()
    {
        var rootNodes = new ObservableCollection<StatementItem>();

        using var connection = CreateConnection();

        // Выбираем детали плазменной резки по всем запланированным дням (с учётом PlanTaskSegments и полистового плана TargetThickness/TargetSteelGrade)
        var command = connection.CreateCommand();
        command.CommandText = @"
            SELECT DISTINCT
                COALESCE(s.PlannedDate, pt.PlannedDate) AS EffectiveDate,
                pt.OrderName,
                d.ProductName,
                d.UnitName,
                d.DrawingNumber,
                d.Name,
                d.SteelGrade,
                d.Thickness,
                d.Dimensions,
                d.Quantity,
                COALESCE(pt.SheetFormat, '1500x6000')
            FROM PlannedTasks pt
            LEFT JOIN PlanTaskSegments s ON s.TaskId = pt.Id
            JOIN Details d ON d.OrderName = pt.OrderName
                AND (pt.ProductName = 'Все изделия' OR pt.ProductName = '' OR d.ProductName = pt.ProductName)
                AND (pt.UnitName = 'Весь узел' OR pt.UnitName = '' OR d.UnitName = pt.UnitName)
                AND (pt.TargetThickness IS NULL OR pt.TargetThickness <= 0 OR ABS(COALESCE(d.Thickness, 0) - pt.TargetThickness) <= 0.05)
                AND (pt.TargetSteelGrade IS NULL OR TRIM(pt.TargetSteelGrade) = '' OR TRIM(COALESCE(d.SteelGrade, '')) = TRIM(pt.TargetSteelGrade))
            WHERE (s.Id IS NOT NULL OR COALESCE(pt.IsNormalPlan, 1) = 1)
              AND COALESCE(pt.IsNormalPlan, 1) = 1
              AND (d.DetailType = 'Плазма' OR d.DetailType = 'Лист' OR d.DetailType IS NULL)
            ORDER BY EffectiveDate DESC, pt.OrderName, d.ProductName, d.UnitName, d.Thickness;";

        using var reader = command.ExecuteReader();

        var dateNodes = new Dictionary<string, StatementItem>();
        var orderNodes = new Dictionary<string, StatementItem>();
        var productNodes = new Dictionary<string, StatementItem>();
        var unitNodes = new Dictionary<string, StatementItem>();

        while (reader.Read())
        {
            string dateStr = reader.GetString(0);
            string orderName = BomCodeNormalizer.CleanHierarchyKey(reader.GetString(1));
            string productName = reader.IsDBNull(2) || string.IsNullOrWhiteSpace(reader.GetString(2))
                ? "Все ведомости"
                : BomCodeNormalizer.CleanHierarchyKey(reader.GetString(2));
            string unitName = reader.IsDBNull(3) || string.IsNullOrWhiteSpace(reader.GetString(3))
                ? "Весь узел"
                : BomCodeNormalizer.CleanHierarchyKey(reader.GetString(3));

            string drawing = reader.IsDBNull(4) ? "" : reader.GetString(4);
            string partName = reader.IsDBNull(5) ? "" : reader.GetString(5);
            string steel = reader.IsDBNull(6) ? "" : reader.GetString(6);
            double rawThickness = reader.IsDBNull(7) ? 0 : reader.GetDouble(7);
            string dims = reader.IsDBNull(8) ? "" : reader.GetString(8);
            int qty = reader.IsDBNull(9) ? 1 : reader.GetInt32(9);
            string sheetFormat = reader.IsDBNull(10) ? "1500x6000" : reader.GetString(10);

            double parsedTh = Detail.ParseThickness(steel, dims);
            double thickness = parsedTh > 0 ? parsedTh : rawThickness;

            // 1. Уровень Даты
            if (!dateNodes.TryGetValue(dateStr, out var dateNode))
            {
                dateNode = new StatementItem { Title = $"📅 План на {dateStr}", Icon = "📅", IsGroup = true, IsExpanded = true };
                dateNodes[dateStr] = dateNode;
                rootNodes.Add(dateNode);
            }

            // 2. Уровень Папки (Заказа)
            string orderKey = $"{dateStr}|{orderName}";
            if (!orderNodes.TryGetValue(orderKey, out var orderNode))
            {
                orderNode = new StatementItem
                {
                    Title = orderName,
                    OrderName = orderName,
                    Icon = "📁",
                    IsGroup = true,
                    IsExpanded = true
                };
                orderNodes[orderKey] = orderNode;
                dateNode.Children.Add(orderNode);
            }

            // 3. Уровень Ведомости
            string productKey = $"{orderKey}|{productName}";
            if (!productNodes.TryGetValue(productKey, out var productNode))
            {
                productNode = new StatementItem
                {
                    Title = productName,
                    OrderName = orderName,
                    ProductName = productName,
                    Icon = "📋",
                    IsGroup = true,
                    IsExpanded = true
                };
                productNodes[productKey] = productNode;
                orderNode.Children.Add(productNode);
            }

            // 4. Уровень Сборочной единицы 1-го уровня
            string unitKey = $"{productKey}|{unitName}";
            if (!unitNodes.TryGetValue(unitKey, out var unitNode))
            {
                unitNode = new StatementItem
                {
                    Title = unitName,
                    OrderName = orderName,
                    ProductName = productName,
                    UnitName = unitName,
                    ProductGroupName = sheetFormat, // Передаём формат листа планового задания
                    Icon = "🧩",
                    IsGroup = true,
                    IsExpanded = false
                };
                unitNodes[unitKey] = unitNode;
                productNode.Children.Add(unitNode);
            }

            // 5. Уровень Детали
            unitNode.Children.Add(new StatementItem
            {
                Title = partName,
                OrderName = orderName,
                ProductName = productName,
                UnitName = unitName,
                ProductGroupName = sheetFormat,
                DrawingNumber = drawing,
                SteelGrade = steel,
                Thickness = thickness > 0 ? thickness.ToString(System.Globalization.CultureInfo.InvariantCulture) : "",
                Profile = dims,
                Quantity = qty,
                Icon = "📄",
                IsGroup = false
            });
        }

        return rootNodes;
    }

    public string GetPlannedSheetFormat(string orderName, string productName, string unitName)
    {
        try
        {
            using var conn = CreateConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                SELECT SheetFormat
                FROM PlannedTasks
                WHERE OrderName = @o
                  AND (@p = '' OR ProductName = @p OR ProductName = 'Все изделия')
                  AND (@u = '' OR UnitName = @u OR UnitName = 'Весь узел')
                  AND SheetFormat IS NOT NULL AND SheetFormat <> ''
                ORDER BY Id DESC
                LIMIT 1;";
            cmd.Parameters.AddWithValue("@o", BomCodeNormalizer.CleanHierarchyKey(orderName));
            cmd.Parameters.AddWithValue("@p", BomCodeNormalizer.CleanHierarchyKey(productName));
            cmd.Parameters.AddWithValue("@u", BomCodeNormalizer.CleanHierarchyKey(unitName));
            var res = cmd.ExecuteScalar() as string;
            return !string.IsNullOrWhiteSpace(res) ? res : "1500x6000";
        }
        catch
        {
            return "1500x6000";
        }
    }
    public int? FindTaskId(string order, string product, string unit)
    {
        try
        {
            using var conn = CreateConnection();
            using var cmd = conn.CreateCommand();
            // ВАЖНО: order/product/unit сюда приходят уже очищенными через CleanTextFromEmoji()
            // (эмодзи/префиксы "Заказ: " убраны), а PlannedTasks хранит "сырые" названия из
            // ведомости как есть — точное сравнение строк в SQL никогда бы не совпало, и TaskId
            // молча оставался бы NULL. Поэтому забираем кандидатов и сравниваем в C#, очищая
            // обе стороны одинаково.
            cmd.CommandText = "SELECT Id, OrderName, ProductName, UnitName FROM PlannedTasks ORDER BY Id DESC;";
            using var r = cmd.ExecuteReader();

            string cleanOrder = CleanForCompare(order);
            string cleanProduct = CleanForCompare(product);
            string cleanUnit = CleanForCompare(unit);

            while (r.Read())
            {
                string rowOrder = r.IsDBNull(1) ? "" : r.GetString(1);
                string rowProduct = r.IsDBNull(2) ? "" : r.GetString(2);
                string rowUnit = r.IsDBNull(3) ? "" : r.GetString(3);

                bool orderMatches = BomCodeNormalizer.CleanHierarchyKey(rowOrder).Equals(cleanOrder, StringComparison.OrdinalIgnoreCase);
                bool productMatches = string.IsNullOrEmpty(cleanProduct)
                    || rowProduct.Equals("Все изделия", StringComparison.OrdinalIgnoreCase)
                    || BomCodeNormalizer.CleanHierarchyKey(rowProduct).Equals(cleanProduct, StringComparison.OrdinalIgnoreCase);
                bool unitMatches = string.IsNullOrEmpty(cleanUnit)
                    || rowUnit.Equals("Весь узел", StringComparison.OrdinalIgnoreCase)
                    || BomCodeNormalizer.CleanHierarchyKey(rowUnit).Equals(cleanUnit, StringComparison.OrdinalIgnoreCase);

                if (orderMatches && productMatches && unitMatches)
                    return Convert.ToInt32(r.GetValue(0));
            }

            return null;
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            return null;
        }
    }

    /// <summary>Та же очистка, что и CleanTextFromEmoji() в NestingTehnologistManageViewModel —
    /// используется здесь для сравнения "сырых" названий из PlannedTasks с уже очищенными.</summary>
    private static string CleanForCompare(string input) => BomCodeNormalizer.CleanHierarchyKey(input);

    public static string FormatTargetSheetSuffix(double? thickness, string? steelGrade)
    {
        if (!thickness.HasValue || thickness.Value <= 0) return "";
        string cleanGrade = Detail.ExtractAjanMaterialName(steelGrade ?? "");
        if (string.IsNullOrWhiteSpace(cleanGrade))
            cleanGrade = (steelGrade ?? "").Trim();
        return string.IsNullOrWhiteSpace(cleanGrade)
            ? $" [{thickness.Value:0.##}мм]"
            : $" [{thickness.Value:0.##}мм {cleanGrade}]";
    }

    /// <summary>
    /// Загружает список отдельных деталей (для галочки «Показывать отдельные детали» и поиска в «Плане»),
    /// сгруппированный по ключу (OrderName|ProductName|UnitName|Thickness|SteelGrade).
    /// </summary>
    public Dictionary<string, List<(string DrawingNumber, string Name, int Quantity)>> GetAllPlasmaDetailsGroupedBySheet()
    {
        var map = new Dictionary<string, List<(string, string, int)>>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var connection = new NpgsqlConnection(_connectionString);
            connection.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = @"
                SELECT
                    COALESCE(NULLIF(TRIM(OrderName), ''), 'Заказ') AS Ord,
                    COALESCE(NULLIF(TRIM(ProductName), ''), 'Без категории') AS Prod,
                    COALESCE(NULLIF(TRIM(UnitName), ''), 'Общий узел') AS Unit,
                    ROUND(CAST(COALESCE(Thickness, 0.0) AS numeric), 2) AS Th,
                    COALESCE(TRIM(SteelGrade), '') AS Steel,
                    COALESCE(TRIM(DrawingNumber), '') AS Drw,
                    COALESCE(TRIM(Name), '') AS Nm,
                    GREATEST(1, COALESCE(Quantity, 1)) AS Qty
                FROM Details
                WHERE (DetailType = 'Плазма' OR DetailType = 'Лист' OR DetailType IS NULL)
                ORDER BY Ord, Prod, Unit, Th, Steel, Drw, Nm;";

            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                string ord = r.GetString(0);
                string prod = r.GetString(1);
                string unit = r.GetString(2);
                double th = r.IsDBNull(3) ? 0 : Convert.ToDouble(r.GetValue(3));
                string steel = r.IsDBNull(4) ? "" : r.GetString(4);
                string drw = r.IsDBNull(5) ? "" : r.GetString(5);
                string nm = r.IsDBNull(6) ? "" : r.GetString(6);
                int qty = r.IsDBNull(7) ? 1 : Convert.ToInt32(r.GetValue(7));

                string key = $"{ord}|{prod}|{unit}|{Math.Round(th, 2).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)}|{steel}";
                if (!map.TryGetValue(key, out var list))
                {
                    list = new List<(string, string, int)>();
                    map[key] = list;
                }
                list.Add((drw, nm, qty));
            }
        }
        catch { }
        return map;
    }

    private List<StatementItem> ReadPlanHierarchySummaryDirect()
    {
        var rootNodes = new List<StatementItem>();
        var orderNodes = new Dictionary<string, StatementItem>(StringComparer.OrdinalIgnoreCase);
        var productNodes = new Dictionary<string, StatementItem>(StringComparer.OrdinalIgnoreCase);
        var unitNodes = new Dictionary<string, StatementItem>(StringComparer.OrdinalIgnoreCase);
        var unitRawEstSum = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        using var connection = new NpgsqlConnection(_connectionString);
        connection.Open();

        // Агрегируем до уровня (OrderName, ProductName, UnitName, Thickness, SteelGrade) на стороне PostgreSQL —
        // получаем 4-й уровень (листы внутри каждой сборочной единицы) с количеством деталей и оценкой времени резки.
        using (var command = connection.CreateCommand())
        {
            command.CommandText = @"
                SELECT
                    COALESCE(NULLIF(TRIM(d.OrderName), ''), 'Заказ') AS Ord,
                    COALESCE(NULLIF(TRIM(d.ProductName), ''), 'Без категории') AS Prod,
                    COALESCE(NULLIF(TRIM(d.UnitName), ''), 'Общий узел') AS Unit,
                    ROUND(CAST(COALESCE(d.Thickness, 0.0) AS numeric), 2) AS Th,
                    COALESCE(TRIM(d.SteelGrade), '') AS Steel,
                    SUM(GREATEST(1, COALESCE(d.Quantity, 1))) AS TotalPieces,
                    COUNT(*) AS PartPositions,
                    SUM(
                        GREATEST(1, COALESCE(d.Quantity, 1)) * (
                            (GREATEST(200.0, COALESCE(d.Length, 0.0)) /
                                CASE
                                    WHEN COALESCE(d.Thickness, 4.0) <= 3.0 THEN 3200.0
                                    WHEN COALESCE(d.Thickness, 4.0) <= 8.0 THEN 2000.0
                                    WHEN COALESCE(d.Thickness, 4.0) <= 16.0 THEN 1100.0
                                    ELSE 650.0
                                END) * 60.0
                            + CASE
                                WHEN COALESCE(d.Thickness, 4.0) <= 4.0 THEN 1.5
                                WHEN COALESCE(d.Thickness, 4.0) <= 12.0 THEN 3.5
                                ELSE 7.0
                              END
                            + 4.0
                        )
                    ) AS EstSec
                FROM Details d
                WHERE (d.DetailType = 'Плазма' OR d.DetailType = 'Лист' OR d.DetailType IS NULL)
                GROUP BY
                    COALESCE(NULLIF(TRIM(d.OrderName), ''), 'Заказ'),
                    COALESCE(NULLIF(TRIM(d.ProductName), ''), 'Без категории'),
                    COALESCE(NULLIF(TRIM(d.UnitName), ''), 'Общий узел'),
                    ROUND(CAST(COALESCE(d.Thickness, 0.0) AS numeric), 2),
                    COALESCE(TRIM(d.SteelGrade), '')
                ORDER BY Ord, Prod, Unit, Th, Steel;";

            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                string orderName = reader.GetString(0);
                string productName = reader.GetString(1);
                string unitName = reader.GetString(2);
                double th = reader.IsDBNull(3) ? 0 : Convert.ToDouble(reader.GetValue(3));
                string rawSteel = reader.IsDBNull(4) ? "" : reader.GetString(4);
                int totalPieces = reader.IsDBNull(5) ? 1 : Convert.ToInt32(reader.GetValue(5));
                int partPositions = reader.IsDBNull(6) ? 1 : Convert.ToInt32(reader.GetValue(6));
                double estSec = reader.IsDBNull(7) ? 0 : reader.GetDouble(7);

                if (th <= 0 && !string.IsNullOrEmpty(rawSteel))
                    th = Detail.ParseThickness(rawSteel, "");

                if (!orderNodes.TryGetValue(orderName, out var orderNode))
                {
                    orderNode = new StatementItem
                    {
                        Title = orderName,
                        OrderName = orderName,
                        Icon = "📁",
                        IsGroup = true
                    };
                    orderNodes[orderName] = orderNode;
                    rootNodes.Add(orderNode);
                }

                string productKey = $"{orderName}|{productName}";
                if (!productNodes.TryGetValue(productKey, out var productNode))
                {
                    productNode = new StatementItem
                    {
                        Title = productName,
                        OrderName = orderName,
                        ProductName = productName,
                        Icon = "📋",
                        IsGroup = true
                    };
                    productNodes[productKey] = productNode;
                    orderNode.Children.Add(productNode);
                }

                string unitKey = $"{productKey}|{unitName}";
                if (!unitNodes.TryGetValue(unitKey, out var unitNode))
                {
                    unitNode = new StatementItem
                    {
                        Title = unitName,
                        OrderName = orderName,
                        ProductName = productName,
                        UnitName = unitName,
                        ProductGroupName = productName,
                        Icon = "🧩",
                        IsGroup = true
                    };
                    unitNodes[unitKey] = unitNode;
                    productNode.Children.Add(unitNode);
                }

                unitRawEstSum.TryGetValue(unitKey, out double prevSum);
                unitRawEstSum[unitKey] = prevSum + estSec;

                if (th > 0)
                {
                    string thText = th.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
                    string shortGrade = Detail.ExtractAjanMaterialName(rawSteel);
                    string displayGrade = !string.IsNullOrWhiteSpace(shortGrade) ? shortGrade : rawSteel;
                    string sheetTitle = string.IsNullOrWhiteSpace(displayGrade)
                        ? $"Лист {th:0.##} мм ({partPositions} поз., {totalPieces} шт.)"
                        : $"Лист {th:0.##} мм · {displayGrade} ({partPositions} поз., {totalPieces} шт.)";

                    // Если одна и та же толщина+марка встретилась с чуть разной строкой SteelGrade — кладём отдельным листом с точным rawSteel
                    unitNode.Children.Add(new StatementItem
                    {
                        Title = sheetTitle,
                        OrderName = orderName,
                        ProductName = productName,
                        UnitName = unitName,
                        Thickness = thText,
                        SteelGrade = rawSteel,
                        Quantity = totalPieces,
                        Length = estSec, // временно храним сырую оценку секунд листа до масштабирования под норму узла
                        Icon = "📄",
                        IsGroup = false
                    });
                }
            }
        }

        // Проставляем резервную оценку времени резки узлам (минимум 15 минут на узел с плазменными деталями)
        foreach (var kv in unitNodes)
        {
            if (unitRawEstSum.TryGetValue(kv.Key, out double rawSum) && rawSum > 0)
                kv.Value.PlasmaCuttingTime = TimeSpan.FromSeconds(Math.Max(900.0, rawSum));
        }

        // Перекрываем точными нормами из листа "Трудоёмкость" (UnitLaborNorms), если они есть
        using (var laborCmd = connection.CreateCommand())
        {
            laborCmd.CommandText = "SELECT OrderName, ProductName, UnitName, PlasmaCuttingSeconds FROM UnitLaborNorms;";
            using var laborReader = laborCmd.ExecuteReader();
            while (laborReader.Read())
            {
                string orderName = laborReader.GetString(0);
                string productName = laborReader.GetString(1);
                string unitName = laborReader.GetString(2);
                double seconds = laborReader.GetDouble(3);
                if (seconds <= 0) continue;

                string unitKey = $"{orderName}|{productName}|{unitName}";
                if (unitNodes.TryGetValue(unitKey, out var unitNode))
                    unitNode.PlasmaCuttingTime = TimeSpan.FromSeconds(seconds);
            }
        }

        // Пропорционально распределяем итоговое время сборочной единицы по её листам (4мм, 6мм, 10мм...),
        // чтобы сумма времён всех листов узла РОВНО совпадала с нормой трудоёмкости самого узла!
        foreach (var kv in unitNodes)
        {
            var unitNode = kv.Value;
            if (unitNode.Children.Count == 0) continue;

            double totalUnitSec = unitNode.PlasmaCuttingTime?.TotalSeconds ?? 0;
            double sumSheetRaw = unitNode.Children.Sum(s => Math.Max(1.0, s.Length));
            foreach (var sheetChild in unitNode.Children)
            {
                double weight = sumSheetRaw > 0 ? Math.Max(1.0, sheetChild.Length) / sumSheetRaw : (1.0 / unitNode.Children.Count);
                double sheetSec = totalUnitSec > 0 ? totalUnitSec * weight : Math.Max(360.0, sheetChild.Length);
                sheetChild.PlasmaCuttingTime = TimeSpan.FromSeconds(Math.Max(360.0, sheetSec)); // минимум 6 мин (MinPlaceableHours)
            }
        }

        foreach (var orderNode in rootNodes)
        {
            double orderSec = 0;
            foreach (var prodNode in orderNode.Children)
            {
                double prodSec = prodNode.Children
                    .Where(u => u.PlasmaCuttingTime.HasValue)
                    .Sum(u => u.PlasmaCuttingTime!.Value.TotalSeconds);
                if (prodSec > 0)
                {
                    prodNode.PlasmaCuttingTime = TimeSpan.FromSeconds(prodSec);
                    orderSec += prodSec;
                }
            }
            if (orderSec > 0)
                orderNode.PlasmaCuttingTime = TimeSpan.FromSeconds(orderSec);
        }

        return rootNodes;
    }

}

public class TimelineWindowSnapshot
{
    public HashSet<DateTime> Shift2Dates { get; } = new();
    public Dictionary<DateTime, List<DaySegmentInfo>> SegmentsByDate { get; } = new();
}

/// <summary>Одна плитка дневного таймлайна (задание + сколько часов у него на этот
/// конкретный день). Заполняется из PlanTaskSegments JOIN PlannedTasks.</summary>
public class DaySegmentInfo
{
    public int TaskId { get; set; }
    public string OrderName { get; set; } = "";
    public string ProductName { get; set; } = "";
    public string UnitName { get; set; } = "";
    public TimeSpan Allocated { get; set; }
    public int SortOrder { get; set; }
    public bool IsUrgent { get; set; }
    public double? NormSeconds { get; set; }
    public double TotalAllocatedAllDaysSeconds { get; set; }
    public double? TargetThickness { get; set; }
    public string TargetSteelGrade { get; set; } = "";
}

/// <summary>Задание, у которого норма трудоёмкости больше, чем сейчас реально расписано по
/// дням — "недорезанный остаток", ожидающий, чтобы его перетащили на какой-то день.</summary>
public class LeftoverTaskInfo
{
    public int TaskId { get; set; }
    public string OrderName { get; set; } = "";
    public string ProductName { get; set; } = "";
    public string UnitName { get; set; } = "";
    public double RemainingSeconds { get; set; }
    public TimeSpan Remaining => TimeSpan.FromSeconds(RemainingSeconds);
    public double? TargetThickness { get; set; }
    public string TargetSteelGrade { get; set; } = "";
}

public class PlanEntry
{
    public string OrderName { get; set; } = "";
    public string ProductName { get; set; } = "";
    public string UnitName { get; set; } = "";
    public DateTimeOffset PlannedDate { get; set; }
    public string SheetFormat { get; set; } = "";
    public bool IsUrgent { get; set; }
    public string Comment { get; set; } = "";

    /// <summary>Норма трудоёмкости, введённая/посчитанная ВРУЧНУЮ (для срочной дорезки и для полистовых/добирающих заданий).</summary>
    public double? ManualNormSeconds { get; set; }

    /// <summary>Опциональный фильтр конкретного листа внутри сборочной единицы (если режем узел по отдельным листам).</summary>
    public double? TargetThickness { get; set; }
    public string? TargetSteelGrade { get; set; }

    /// <summary>true — обычное плановое задание из ведомости (целый узел или его лист); false — срочная внеплановая дорезка брака.</summary>
    public bool IsNormalPlan { get; set; } = true;
}

/// <summary>Найденная по поиску деталь (для срочной дорезки) — берётся напрямую из уже
/// импортированной ведомости (Details), т.к. там уже есть марка стали, толщина и суммарная
/// длина реза одной штуки (используется и для генерации программ раскроя).</summary>
public class DetailSearchResult
{
    public string DrawingNumber { get; set; } = "";
    public string Name { get; set; } = "";
    public string SteelGrade { get; set; } = "";
    public double Thickness { get; set; }
    public double LengthMm { get; set; }
    public string OrderName { get; set; } = "";
    public string ProductName { get; set; } = "";
    public string UnitName { get; set; } = "";

    public string Title => string.IsNullOrEmpty(DrawingNumber)
        ? Name
        : $"{DrawingNumber} - {Name}";
}

/// <summary>Один вариант нормы резки (марка/толщина/режим тока-газа) из CncCuttingNorms —
/// для конкретной толщины детали может быть несколько режимов (разный ток/газ), выбор
/// какой из них реально используется на станке — решение технолога, не автоматика.</summary>
public class CncNormOption
{
    public string AmpMode { get; set; } = "";
    public double ThicknessMm { get; set; }
    public double CuttingSpeedMmPerMin { get; set; }
    public double PiercingTimeSec { get; set; }

    /// <summary>Толщина нормы совпадает с толщиной детали ТОЧНО — если нет ни одной точной,
    /// показываем ближайшую по толщине норму, но явно помечаем её как приблизительную.</summary>
    public bool IsExactThickness { get; set; }

    public string Title => IsExactThickness
        ? $"{AmpMode} ({ThicknessMm:0.#} мм)"
        : $"{AmpMode} (≈{ThicknessMm:0.#} мм, ближайшая — точной нормы на эту толщину нет)";
}
