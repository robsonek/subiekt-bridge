using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using SubiektBridge.Api.Configuration;
using SubiektBridge.Api.Models;

namespace SubiektBridge.Api.Sfera;

/// <summary>
/// Prawdziwa sesja COM/Sfera Subiekt GT. Wyłącznie Windows.
///
/// Architektura:
/// - <c>dynamic</c> + <c>Type.GetTypeFromProgID("InsERT.GT")</c> - late binding, bez TLB.
/// - Stringi przekazujemy do COM jako standardowe .NET <c>string</c> (UTF-16). COM marshaler
///   konwertuje je do <c>BSTR</c> automatycznie. Subiekt wewnętrznie konwertuje na CP1250
///   przy zapisie do MSSQL - my się tym nie zajmujemy.
/// - Dedykowany STA thread + kolejka <see cref="BlockingCollection{T}"/> dla wszystkich
///   wywołań COM. KLUCZOWE: <c>InsERT.GT</c> jest STA (apartment threaded), a thread pool
///   ASP.NET Core jest MTA. Próba <c>Activator.CreateInstance</c> z MTA threada na STA-only
///   in-proc COM rzuca <c>0x8000FFFF E_UNEXPECTED</c>. Wszystkie operacje muszą wykonać się
///   na tym samym STA threadzie.
/// - Sesja trzymana przez cały czas życia procesu (lazy init), auto-recreate przy crashu.
///
/// Wymagania na Windowsie klienta:
/// - Subiekt GT zainstalowany (32-bit - cała linia GT jest x86)
/// - Sfera aktywna i wykupiona dla operatora
/// - Bridge zbudowany jako win-x86 (in-proc COM = bit-level musi pasować)
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class RealSferaSession : ISferaSession
{
    private readonly SubiektOptions _options;
    private readonly BridgeOptions _bridgeOptions;
    private readonly ILogger<RealSferaSession> _logger;
    private readonly Thread _staThread;
    private readonly BlockingCollection<Action> _workQueue = new();
    // Stan kolejki STA dla /health (queue_depth, busy_for_seconds) - czytany poza STA, patrz HealthAsync.
    private readonly StaQueueMonitor _staMonitor = new();
    /// <summary>Ile /health czeka na sondę sesji w kolejce STA, zanim zgłosi "busy" (zimne otwarcie sesji na prod: 1-2,2 s).</summary>
    private static readonly TimeSpan HealthProbeBudget = TimeSpan.FromSeconds(5);
    /// <summary>Jak długo porażka ostatniej sondy jest zgłaszana (503) zamiast "busy", gdy kolejna sonda nie mieści się w budżecie.</summary>
    private static readonly TimeSpan HealthProbeFailureMaxAge = TimeSpan.FromSeconds(60);
    // Migawka ostatniej zakończonej sondy - publikowana na STA, czytana przez /health poza STA (patrz HealthProbeMemory).
    private readonly HealthProbeMemory _healthMemory = new();
    private dynamic? _subiekt;
    private DateTimeOffset? _lastInvoiceAt;
    private string? _subiektVersion;
    private string? _lastError;
    private bool _disposed;

    // Journal ksiegowania /book (write-ahead hb_id -> nzf_id) - patrz IdempotencyStore.SavePendingBookingAsync.
    private readonly Idempotency.IdempotencyStore _journal;

    public RealSferaSession(SubiektOptions options, BridgeOptions bridgeOptions, ILogger<RealSferaSession> logger, Idempotency.IdempotencyStore journal)
    {
        _options = options;
        _bridgeOptions = bridgeOptions;
        _logger = logger;
        _journal = journal;

        _staThread = new Thread(WorkerLoop)
        {
            Name = "Sfera-STA-Worker",
            IsBackground = true,
        };
        _staThread.SetApartmentState(ApartmentState.STA);
        _staThread.Start();
    }

    /// <summary>Ostatni błąd Sfery (do prezentacji w /health endpoint).</summary>
    public string? LastError => _lastError;

    private void WorkerLoop()
    {
        _logger.LogInformation("Sfera STA worker started, ApartmentState={State}",
            Thread.CurrentThread.GetApartmentState());

        try
        {
            foreach (var work in _workQueue.GetConsumingEnumerable())
            {
                _staMonitor.Started(DateTimeOffset.UtcNow);
                try
                {
                    work();
                }
                catch (Exception ex)
                {
                    // Wyjątki delegowane do TaskCompletionSource w wywołaniu.
                    _logger.LogDebug(ex, "STA worker action threw (delegated to caller)");
                }
                finally
                {
                    _staMonitor.Finished();
                }
            }
        }
        catch (ObjectDisposedException)
        {
            // DisposeAsync zdazyl zwolnic kolejke (Join >5 s przy dlugim jobie) - bez tego catch
            // wyjatek na watku STA wywalilby proces i pominal Zakoncz() sesji.
            _logger.LogWarning("STA worker: kolejka zwolniona w trakcie pracy - zamykam sesje");
        }
        finally
        {
            // Sesję zamykamy na tym samym STA threadzie.
            ResetSessionOnSta();
        }
    }

    /// <summary>
    /// Wykonuje funkcję na STA threadzie i zwraca Task. Kolejka serializuje wywołania
    /// (jeden COM call naraz, bez race conditions w sesji Sfery).
    /// </summary>
    private Task<T> RunOnStaAsync<T>(Func<T> func, CancellationToken ct)
    {
        if (_disposed)
        {
            return Task.FromException<T>(new ObjectDisposedException(nameof(RealSferaSession)));
        }

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);

        // Cancellation: jeśli token anulowany przed startem - od razu cancel.
        // Rejestrację zwalniamy po wykonaniu joba, inaczej token trzyma referencję do tcs.
        var registration = ct.Register(() => tcs.TrySetCanceled(ct));

        _staMonitor.Enqueued();
        try
        {
            _workQueue.Add(() =>
            {
                try
                {
                    if (ct.IsCancellationRequested)
                    {
                        tcs.TrySetCanceled(ct);
                        return;
                    }
                    tcs.TrySetResult(func());
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
                finally
                {
                    registration.Dispose();
                }
            }, CancellationToken.None);
        }
        catch
        {
            // Kolejka zamknieta (Dispose w trakcie) - job nie ruszy, wiec jego finally nie zwolni rejestracji.
            registration.Dispose();
            _staMonitor.Abandoned();
            throw;
        }

        return tcs.Task;
    }

    private dynamic Session
    {
        get
        {
            if (_subiekt is null)
            {
                _subiekt = OpenSession();
            }
            return _subiekt;
        }
    }

    private dynamic OpenSession()
    {
        _logger.LogInformation("Opening Sfera session: server={Server}, db={Db}, operator={Operator}, apartment={Apt}",
            _options.Server, _options.Database, _options.Operator,
            Thread.CurrentThread.GetApartmentState());

        var gtType = Type.GetTypeFromProgID("InsERT.GT")
            ?? throw new InvalidOperationException(
                "ProgID 'InsERT.GT' nie znaleziony. Zainstaluj Subiekt GT i Sferę na tym hoście.");
        var dodatkiType = Type.GetTypeFromProgID("InsERT.Dodatki")
            ?? throw new InvalidOperationException(
                "ProgID 'InsERT.Dodatki' nie znaleziony.");

        dynamic gt = Activator.CreateInstance(gtType)!;
        dynamic dodatki = Activator.CreateInstance(dodatkiType)!;

        gt.Produkt = _options.Product;            // 1 = Subiekt
        gt.Autentykacja = _options.Authentication; // 0 = SQL auth
        gt.Serwer = _options.Server;
        gt.Uzytkownik = _options.DbUser;
        gt.UzytkownikHaslo = dodatki.Szyfruj(_options.DbPassword);
        gt.Baza = _options.Database;
        gt.Operator = _options.Operator;
        gt.OperatorHaslo = dodatki.Szyfruj(_options.OperatorPassword);

        // Uruchom(TypDopasowania, TypUruchomienia): 0 = gtaUruchomDopasuj (podłącz się do
        // działającej instancji na tym serwerze/bazie), 4 = gtaUruchomWTle (bez okna/UI).
        dynamic session = gt.Uruchom(0, 4);

        try { _subiektVersion = (string?)session.Aplikacja?.Wersja; } catch { /* opcjonalne */ }

        _lastError = null;
        return session;
    }

    /// <summary>
    /// [STA] Preflight mutacji (spec W3, „kod błędu = dowód o skutku"): zanim cokolwiek zapiszemy, sesja musi ŻYĆ.
    /// _subiekt null → OpenSession (wyjątek = SferaUnavailableException, nic nie zapisano). _subiekt ustawione →
    /// sonda IsSessionAlive() (OtworzKolekcje dok_Id=-1, runda do SQL); martwa (sonda ją resetuje) → JEDNA próba
    /// ponownego otwarcia w tym samym żądaniu (samonaprawa po restarcie Subiekta bez dodatkowej rundy klienta),
    /// dopiero jej porażka = 503 SUBIEKT_UNAVAILABLE. Po preflight obowiązuje dotychczasowa semantyka - żadnego
    /// mapowania błędów RPC na 503 po pierwszym zapisie (wynik nieznany ≠ „ponów").
    /// </summary>
    private void EnsureSessionForMutation()
    {
        if (_subiekt is not null && IsSessionAlive()) return;
        try { _ = Session; }
        catch (Exception ex)
        {
            _lastError = $"{ex.GetType().Name}: {ex.Message}";
            _logger.LogError(ex, "Preflight mutacji: nie mozna otworzyc sesji Sfery - 503, nic nie zapisano");
            ResetSessionOnSta();
            throw new SferaUnavailableException($"Sesja Sfery niedostepna (nie mozna otworzyc: {ex.Message}) - nic nie zapisano, ponow pozniej.", ex);
        }
    }

    /// <summary>Mutacja na STA z preflightem sesji (patrz EnsureSessionForMutation).</summary>
    private Task<T> RunMutationOnStaAsync<T>(Func<T> core, CancellationToken ct)
        => RunOnStaAsync(() => { EnsureSessionForMutation(); return core(); }, ct);

    // -------------------------- Health --------------------------

    public async Task<SferaHealthDto> HealthAsync(CancellationToken ct)
    {
        // Sonda stoi w tej samej kolejce STA co wszystko inne. Czekamy na nią najwyżej HealthProbeBudget: gdy STA jest zajęty długim
        // jobem, zgłaszamy "busy" z prawdziwym stanem kolejki zamiast wisieć do limitu klienta (do v0.23.0: 30 s i 503 - most wyglądał
        // na martwy). Po budżecie token sondy jest anulowany, więc RunOnStaAsync pominie ją, gdy dojdzie do czoła kolejki.
        var (probed, probeResult) = await StaProbe.RunAsync(token => RunOnStaAsync(() =>
        {
            SferaHealthDto result;
            try
            {
                _ = Session; // trigger lazy open
                // Sonda (jedna runda do SQL): "_subiekt ustawione" to nie "sesja zyje" - operator mogl zamknac
                // Subiekta; bez sondy health mowil "active" az do pierwszego padnietego zadania.
                result = IsSessionAlive()
                    ? new SferaHealthDto(_subiektVersion ?? "unknown", true, _lastInvoiceAt, null)
                    : new SferaHealthDto("unknown", false, _lastInvoiceAt, _lastError);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Sfera health check failed");
                _lastError = $"{ex.GetType().Name}: {ex.Message}";
                ResetSessionOnSta();
                result = new SferaHealthDto("unknown", false, _lastInvoiceAt, _lastError);
            }
            // Wynik zapamiętany także wtedy, gdy wołający już nie czeka (sonda trwała dłużej niż budżet) - patrz HealthProbeMemory.
            _healthMemory.Record(result, DateTimeOffset.UtcNow);
            return result;
        }, token), HealthProbeBudget, ct);

        SferaHealthDto sfera;
        if (probed && probeResult is not null)
        {
            sfera = probeResult;
        }
        else
        {
            // Poza STA: żadnych odczytów żywych pól sesji - migawka ostatniej sondy. Świeża porażka sondy (np. otwarcie sesji trwające
            // dłużej niż budżet przy niedostępnym Subiekcie) wraca jako 503, nie jako "busy".
            sfera = _healthMemory.WhenProbeTimedOut(DateTimeOffset.UtcNow, HealthProbeFailureMaxAge);
        }

        // SQL poza STA: ping nie blokuje kolejki COM (connect timeout do 5 s).
        var sqlError = await PingSqlAsync(ct);
        var queue = _staMonitor.Snapshot(DateTimeOffset.UtcNow);
        if (sfera.StaBusy)
        {
            _logger.LogWarning("Health: watek STA zajety od {BusyFor:F0} s, kolejka {Depth} - sonda sesji pominieta (status busy)",
                queue.BusyFor?.TotalSeconds ?? 0, queue.Depth);
        }
        return sfera with
        {
            SqlConnectionOk = sqlError is null,
            SqlError = sqlError,
            QueueDepth = queue.Depth,
            StaBusyForSeconds = queue.BusyFor?.TotalSeconds,
        };
    }

    /// <summary>
    /// SELECT 1 przez własny SqlConnection (te same credentials co raw SQL). /health wcześniej sprawdzał
    /// tylko sesję COM, więc zepsuty SqlClient (hasło, TLS, sterownik) wychodził dopiero na pierwszym
    /// /bank-transactions albo przy FS dla firmy (503 CONTRACTOR_LOOKUP_UNAVAILABLE). Zwraca null gdy OK, inaczej opis błędu.
    /// </summary>
    private async Task<string?> PingSqlAsync(CancellationToken ct)
    {
        try
        {
            var connStr = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(SqlConnStr()) { ConnectTimeout = 5 }.ToString();
            await using var conn = new Microsoft.Data.SqlClient.SqlConnection(connStr);
            await conn.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT 1";
            cmd.CommandTimeout = 5;
            await cmd.ExecuteScalarAsync(ct);
            return null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Health: test polaczenia SQL padl");
            return $"{ex.GetType().Name}: {ex.Message}";
        }
    }

    // -------------------------- Query (read-only listing) --------------------------

    public Task<IReadOnlyList<InvoiceQueryItemDto>> QueryInvoicesAsync(InvoiceQueryRequestDto request, CancellationToken ct)
    {
        // Od v0.21.6 listing idzie z read-only SQL POZA STA (InvoiceListingSql): enumeracja kolekcji przez COM kosztuje 0,5-1,5 s na
        // dokument (prod 2026-11-10: 100 FS nie mieściło się w 30 s), a każdy taki job blokuje pozostałe wywołania Sfery. Ścieżka COM
        // zostaje WYŁĄCZNIE jako jawny przełącznik awaryjny (Bridge:InvoiceListingViaSql=false) - nigdy cichy fallback po błędzie SQL
        // (wróciłby tryb blokujący most); błąd SQL = wyjątek = 502 SUBIEKT_QUERY_FAILED (odczyt, retry-safe).
        if (_bridgeOptions.InvoiceListingViaSql) return QueryInvoicesSqlAsync(request, ct);

        // Token idzie TAKŻE do rdzenia: RunOnStaAsync sprawdza go tylko przed startem, a listing po rozłączeniu klienta
        // (timeout 30 s) mielił dalej do 1000 dokumentów i blokował kolejkę STA dla wszystkich (incydent 2026-11-09).
        return RunOnStaAsync<IReadOnlyList<InvoiceQueryItemDto>>(() => QueryInvoicesCore(request, ct), ct);
    }

    /// <summary>
    /// [poza STA] Listing z dok__Dokument + adr__Ewid (InvoiceListingSql.Build/Map). Widzi WSZYSTKIE magazyny (opcjonalny filtr
    /// dok_MagId), pomija anulowane (dok_Status = 2). ConnectTimeout 5 s / CommandTimeout 15 s jak GetInvoiceRevisionsAsync.
    /// </summary>
    private async Task<IReadOnlyList<InvoiceQueryItemDto>> QueryInvoicesSqlAsync(InvoiceQueryRequestDto request, CancellationToken ct)
    {
        IReadOnlyCollection<long>? nipContractorIds = null;
        if (!string.IsNullOrWhiteSpace(request.Nip))
        {
            nipContractorIds = FindContractorIdsByNip(request.Nip);
            if (nipContractorIds.Count == 0)
            {
                _logger.LogInformation("QueryInvoices(SQL): brak kontrahenta z NIP {Nip} - pusty wynik", request.Nip);
                return Array.Empty<InvoiceQueryItemDto>();
            }
        }

        var limit = Math.Clamp(request.Limit <= 0 ? 200 : request.Limit, 1, 1000);
        var query = InvoiceListingSql.Build(request, limit, nipContractorIds);
        _logger.LogInformation("QueryInvoices(SQL) type={Type} from={From} to={To} notes={HasNotes} nip={HasNip} mag={Mag} limit={Limit}",
            request.Type, request.From, request.To, !string.IsNullOrWhiteSpace(request.NotesContains), nipContractorIds is not null,
            request.WarehouseSubiektId, limit);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var connStr = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(SqlConnStr()) { ConnectTimeout = 5 }.ToString();
        await using var conn = new Microsoft.Data.SqlClient.SqlConnection(connStr);
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = query.Sql;
        cmd.CommandTimeout = 15;
        foreach (var p in query.Parameters)
        {
            cmd.Parameters.Add(p.Name, p.Type).Value = p.Value;
        }

        var items = new List<InvoiceQueryItemDto>(limit);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var names = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
        while (await reader.ReadAsync(ct))
        {
            var row = new Dictionary<string, object?>(names.Length, StringComparer.Ordinal);
            for (int i = 0; i < names.Length; i++)
            {
                row[names[i]] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            }
            items.Add(InvoiceListingSql.Map(row));
        }

        _logger.LogInformation("QueryInvoices(SQL): {Count} wierszy w {Ms} ms", items.Count, sw.ElapsedMilliseconds);
        return items;
    }

    private IReadOnlyList<InvoiceQueryItemDto> QueryInvoicesCore(InvoiceQueryRequestDto request, CancellationToken ct)
    {
        // NIP nie jest kolumna dok__Dokument (siedzi w adr__Ewid) - najpierw NIP -> kh_Id przez SQL,
        // potem zawezamy OtworzKolekcje po kontrahencie dokumentu. Brak kontrahenta = pusty wynik.
        IReadOnlyCollection<long>? nipContractorIds = null;
        if (!string.IsNullOrWhiteSpace(request.Nip))
        {
            nipContractorIds = FindContractorIdsByNip(request.Nip);
            if (nipContractorIds.Count == 0)
            {
                _logger.LogInformation("QueryInvoices: brak kontrahenta z NIP {Nip} - pusty wynik", request.Nip);
                return Array.Empty<InvoiceQueryItemDto>();
            }
        }

        var limit = Math.Clamp(request.Limit <= 0 ? 200 : request.Limit, 1, 1000);
        // Typ FS/KFS filtruje SQL po dok_Typ (plan.SqlClause) - Sfera zwraca same faktury, zamiast wszystkich dokumentów z okna
        // dat, z których most ładował przez COM do 1000 i dopiero po mapowaniu odrzucał PZ/WZ/ZK (incydent 2026-11-09).
        // dok_NumerPelny to atrybut COM, nie kolumna - typ spoza FS/KFS zostaje po prefiksie numeru (plan.ClientPrefix, limit*5).
        var plan = InvoiceQueryFields.PlanType(request.Type, limit);
        var filter = BuildInvoiceQueryFilter(request, nipContractorIds, plan.SqlClause);
        // Sfera dokumentacja nie udostepnia listy kolumn dok__Dokument; dok_Id jest
        // bezpieczne (PK), data wystawienia ma rozne nazwy w roznych wersjach Subiekta
        // (dok_DataWyst vs dok_DataWystawienia) - sortujemy po dok_Id DESC zeby dostac
        // najnowsze (Subiekt nadaje rosnace ID).
        var sort = "dok_Id DESC";

        _logger.LogInformation("QueryInvoices filter={Filter} sort={Sort} limit={Limit} fetchCap={FetchCap}",
            filter, sort, limit, plan.FetchCap);

        dynamic kolekcja = Session.SuDokumentyManager.OtworzKolekcje(filter, sort);
        try
        {
            return EnumerateInvoiceQueryItems((object)kolekcja, plan.ClientPrefix, plan.FetchCap, limit, ct);
        }
        finally
        {
            // Kolekcja to osobny RCW - bez release powolny wyciek na STA (audyt 2026-06-10).
            try { Marshal.ReleaseComObject(kolekcja); } catch { /* cleanup */ }
        }
    }

    private IReadOnlyList<InvoiceQueryItemDto> EnumerateInvoiceQueryItems(dynamic kolekcja, string? clientTypePrefix, int fetchCap, int limit, CancellationToken ct)
    {
        // Liczba moze byc int albo Variant - cast defensywnie.
        int total;
        try { total = Convert.ToInt32(kolekcja.Liczba); }
        catch (Exception ex)
        {
            _logger.LogError(ex, "QueryInvoices: nie mozna odczytac kolekcja.Liczba");
            throw;
        }
        _logger.LogInformation("QueryInvoices: kolekcja zwrocila {Total} dokumentow (cap={Limit})", total, limit);

        var items = new List<InvoiceQueryItemDto>(Math.Min(total, limit));
        Func<object, InvoiceQueryItemDto> map = dok => MapDokumentToQueryItem(dok);
        Action<Exception> onMapError = mapEx => _logger.LogWarning(mapEx, "QueryInvoices: skip dokument (mapping error)");
        Action<object> close = dok => { try { ((dynamic)dok).Zamknij(); } catch { /* best-effort cleanup */ } };

        // Pętla (limit/fetchCap/anulowanie/zamykanie) = InvoiceListingScan.Collect (testowalny bez COM).
        // Sfera eksportuje IEnumVARIANT (VBA For Each dziala) - uzywamy IEnumerable.
        // Fallback: Element(i) w razie gdyby IEnumVARIANT nie byl wystawiony.
        try
        {
            InvoiceListingScan.Collect(((System.Collections.IEnumerable)kolekcja).Cast<object>(), items, map,
                clientTypePrefix, fetchCap, limit, ct, onMapError, close);
        }
        catch (InvalidCastException) when (items.Count == 0)
        {
            // Fallback tylko gdy enumeracja nie ruszyla (inaczej dublowalby juz zebrane wiersze).
            // Kolekcje Sfery sa 1-indeksowane (CHM _Kolekcja_Element: 1..Liczba).
            _logger.LogInformation("QueryInvoices: IEnumerable nie dostepne - fallback na Element(i)");
            object kolekcjaObj = (object)kolekcja;
            var elements = InvoiceListingScan.ElementsByIndex(Math.Min(total, fetchCap),
                element: i => (object?)((dynamic)kolekcjaObj).Element(i), ct,
                onReadError: (i, ex) => _logger.LogWarning(ex, "QueryInvoices: skip dokument (Element({Index}) error)", i));
            InvoiceListingScan.Collect(elements, items, map, clientTypePrefix, fetchCap, limit, ct, onMapError, close);
        }

        return items;
    }

    /// <summary>
    /// Buduje SQL WHERE clause z białej listy pól. Klient nie podaje raw SQL —
    /// strony są escapeowane (single quote -&gt; double single quote), daty walidowane
    /// po regex YYYY-MM-DD.
    /// </summary>
    private static string BuildInvoiceQueryFilter(InvoiceQueryRequestDto r, IReadOnlyCollection<long>? nipContractorIds, string? typeClause)
    {
        var clauses = new List<string>();

        // Typ FS/KFS po kolumnie dok_Typ (InvoiceQueryFields.PlanType) - NIE po numerze: dok_NumerPelny to atrybut COM
        // (computed), nie kolumna w dok__Dokument - SQL "LIKE 'FS %'" zwraca 0x80040E14. Typ bez mapowania na dok_Typ
        // zostaje client-side (po MapDokumentToQueryItem) na bazie response.number.
        if (typeClause is not null) clauses.Add(typeClause);

        // Daty - dok_DataWyst (krotka nazwa kolumny w Subiekt GT).
        if (IsValidIsoDate(r.From)) clauses.Add($"dok_DataWyst >= '{r.From}'");
        if (IsValidIsoDate(r.To))   clauses.Add($"dok_DataWyst <= '{r.To}'");

        if (!string.IsNullOrWhiteSpace(r.NotesContains))
            clauses.Add($"dok_Uwagi LIKE '%{EscapeLikePattern(r.NotesContains)}%'");

        // Kolumna dok_NabKodSlownik NIE istnieje (zrzut schematu 1.88) - filtr po NIP szedl w SQL error.
        // Kontrahent FS/KFS = dok_PlatnikId (szczegoly w InvoiceQueryFields.ContractorClause).
        if (nipContractorIds is not null && InvoiceQueryFields.ContractorClause(nipContractorIds) is { } contractorClause)
            clauses.Add(contractorClause);

        // warehouse_subiekt_id także w ścieżce COM (Greptile PR #28) - OtworzKolekcje i tak widzi tylko magazyn sesji, więc inny
        // magazyn da pustą listę zamiast dokumentów cudzego magazynu.
        if (InvoiceQueryFields.WarehouseClause(r.WarehouseSubiektId) is { } warehouseClause)
            clauses.Add(warehouseClause);

        return clauses.Count == 0 ? "dok_Id > 0" : string.Join(" AND ", clauses);
    }

    // TryParseExact, NIE regex (spójnie z InvoicesController.IsIsoDateOrEmpty): kształt
    // YYYY-MM-DD przepuszczałby daty niemożliwe kalendarzowo (2026-02-31), które w SQL
    // ('dok_DataWyst >= ...') kończą się błędem konwersji -> 502 zamiast pominięcia filtra.
    private static bool IsValidIsoDate(string? s) =>
        !string.IsNullOrWhiteSpace(s)
        && DateTime.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out _);

    /// <summary>
    /// Escape dla literału użytego we wzorcu LIKE. Poza apostrofem neutralizuje wildcardy
    /// MSSQL: <c>%</c> (dowolny ciąg), <c>_</c> (dowolny znak), <c>[</c> (klasa znaków) -
    /// przez opakowanie w klasę znaków <c>[x]</c>. Bez tego referencja typu
    /// "system_order_123" dopasowałaby też "systemXorderX123" → fałszywy 409 DUPLICATE
    /// (audyt 2026-06-10 pkt 6). Kolejność: najpierw '[', potem '%' i '_' (wstawiane
    /// nawiasy nie są ponownie przetwarzane).
    /// </summary>
    private static string EscapeLikePattern(string s) => s
        .Replace("[", "[[]")
        .Replace("%", "[%]")
        .Replace("_", "[_]")
        .Replace("'", "''");

    private InvoiceQueryItemDto MapDokumentToQueryItem(dynamic dok)
    {
        long subiektId = (long)dok.Identyfikator;
        string number = (string)dok.NumerPelny ?? "";
        string type = number.Split(' ', 2)[0]; // "FS 1/2026" -> "FS"

        // Pola czasem nieobecne dla niektórych typów - czytamy defensywnie.
        DateTimeOffset? issueDate = TryGetDate(dok, "DataWystawienia");
        long? contractorId = TryGetLong(dok, "KontrahentId");
        string? notes = TryGetString(dok, "Uwagi");
        decimal? gross = TryGetDecimal(dok, "WartoscBrutto")
            ?? TryGetDecimal(dok, "KwotaBrutto")
            ?? TryGetDecimal(dok, "KwotaDoZaplaty");
        decimal? net = TryGetDecimal(dok, "WartoscNetto");
        decimal? vat = TryGetDecimal(dok, "WartoscVat");

        // NIP/Nazwa kontrahenta - NabywcaInfo na SuDokument bywa pusty, wiec czytamy kartoteke po KontrahentId
        // (od v0.21.7 read-only SQL z adr__Ewid zamiast Kontrahenci.Wczytaj - ReadContractorNipName).
        var (nip, nazwa) = contractorId is { } cid ? ReadContractorNipName(cid, nameof(MapDokumentToQueryItem)) : (null, null);

        return new InvoiceQueryItemDto(
            SubiektId: subiektId,
            Number: number,
            Type: type,
            IssueDate: issueDate?.ToString("yyyy-MM-dd"),
            ContractorId: contractorId,
            ContractorNip: nip,
            ContractorName: nazwa,
            NetAmount: net,
            VatAmount: vat,
            GrossAmount: gross,
            Notes: notes);
    }

    /// <summary>
    /// [STA] NIP + Nazwa kontrahenta - od v0.21.7 z read-only SQL (adr__Ewid, ContractorNipName; spec
    /// docs/superpowers/specs/2026-11-11-kontrahent-nip-nazwa-sql-design.md) zamiast COM Kontrahenci.Wczytaj, ktore uruchamia procedure InsERT
    /// (zly plan w SQL Serverze klienta 2026-11-09: ~2,4 s na kazdy GET /invoices/{id} i /receipts/{id}). Wartosci bajt w bajt jak z COM
    /// (bez trim, osoba bez NIP = ""). Awaria SQL -> dawna sciezka COM + WARNING; Bridge:ContractorReadViaSql=false -> tylko COM.
    /// Best-effort jak dotad: nigdy nie rzuca, blad obu sciezek -> (null, null).
    /// </summary>
    private (string? Nip, string? Name) ReadContractorNipName(long contractorId, string caller)
        => ContractorNipName.Resolve(contractorId, _bridgeOptions.ContractorReadViaSql,
            ReadContractorNipNameSql,
            id => ReadContractorNipNameCom(id, caller),
            ex => _logger.LogWarning(ex,
                "{Caller}: NIP/nazwa kontrahenta {Id} z SQL nieudane - powrot do COM Kontrahenci.Wczytaj (wolniej, ten sam wynik)",
                caller, contractorId));

    /// <summary>
    /// [STA, synchronicznie - jak FindContractorIdByNip/ReadReceiptSqlFacts] Punktowy odczyt po UNIQUE(adr_IdObiektu, adr_TypAdresu) trwa
    /// milisekundy, wiec kolejka STA jest praktycznie wolna (wyniesienie poza STA = przebudowa 5 sciezek, w tym petli open-receivables).
    /// ConnectTimeout 5 s jak listing/rewizje (ten sam ciag polaczenia = wspolna pula; przy padnietym SQL pula blokuje kolejne otwarcia,
    /// wiec 5 s nie placi kazde zadanie), CommandTimeout 5 s. Wyjatek propaguje do ContractorNipName.Resolve (-> sciezka COM).
    /// </summary>
    private (string? Nip, string? Name) ReadContractorNipNameSql(long contractorId)
    {
        var parameter = ContractorNipName.Parameter(contractorId);
        var connStr = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(SqlConnStr()) { ConnectTimeout = 5 }.ToString();
        using var conn = new Microsoft.Data.SqlClient.SqlConnection(connStr);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = ContractorNipName.Sql;
        cmd.CommandTimeout = 5;
        cmd.Parameters.Add(parameter.Name, parameter.Type).Value = parameter.Value;
        using var reader = cmd.ExecuteReader(System.Data.CommandBehavior.SingleRow);
        if (!reader.Read()) return ContractorNipName.Map(null);

        var row = new Dictionary<string, object?>(reader.FieldCount, StringComparer.Ordinal);
        for (int i = 0; i < reader.FieldCount; i++)
        {
            row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
        }
        return ContractorNipName.Map(row);
    }

    /// <summary>
    /// [STA] Dawna sciezka (do v0.21.6 jedyna): Kontrahenci.Wczytaj z deterministycznym zwolnieniem RCW: Zamknij + Marshal.ReleaseComObject
    /// w finally (takze gdy Zamknij rzuci - Codex r4 #5); uchwyt jako object (bez dynamic do prywatnych helperow). Best-effort: blad -> (null, null).
    /// </summary>
    private (string? Nip, string? Name) ReadContractorNipNameCom(long contractorId, string caller)
    {
        object? kontr = null;
        try
        {
            kontr = (object?)Session.Kontrahenci.Wczytaj(contractorId);
            if (kontr is null) return (null, null);
            return (TryGetString(kontr, "NIP"), TryGetString(kontr, "Nazwa"));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "{Caller}: Kontrahenci.Wczytaj({Id}) failed", caller, contractorId);
            return (null, null);
        }
        finally
        {
            if (kontr is not null)
            {
                try { ((dynamic)kontr).Zamknij(); } catch { /* best-effort */ }
                try { Marshal.ReleaseComObject(kontr); } catch { /* RCW already released */ }
            }
        }
    }

    /// <summary>
    /// Statyczne pomocniki do odczytu atrybutow COM (bez session lookup) - dla foreach gdzie
    /// nie chcemy ryzykowac N+1 obciaznia Sfery na duzych kolekcjach. Uzywane m.in. przez
    /// ResolveContractor (Nazwa/NIP kontrahenta per wiersz open-receivables, N+1 <= limit).
    /// </summary>
    private static string? TryGetString(dynamic obj, string prop)
    {
        try { var v = obj.GetType().InvokeMember(prop, BindingFlags.GetProperty | BindingFlags.Instance | BindingFlags.Public, null, obj, null); return v?.ToString(); }
        catch { return null; }
    }
    private static long? TryGetLong(dynamic obj, string prop)
    {
        try { var v = obj.GetType().InvokeMember(prop, BindingFlags.GetProperty | BindingFlags.Instance | BindingFlags.Public, null, obj, null); return v == null ? null : Convert.ToInt64(v); }
        catch { return null; }
    }
    private static decimal? TryGetDecimal(dynamic obj, string prop)
    {
        try { var v = obj.GetType().InvokeMember(prop, BindingFlags.GetProperty | BindingFlags.Instance | BindingFlags.Public, null, obj, null); return v == null ? null : Convert.ToDecimal(v); }
        catch { return null; }
    }
    private static DateTimeOffset? TryGetDate(dynamic obj, string prop)
    {
        try { var v = obj.GetType().InvokeMember(prop, BindingFlags.GetProperty | BindingFlags.Instance | BindingFlags.Public, null, obj, null); return v == null ? null : new DateTimeOffset(Convert.ToDateTime(v)); }
        catch { return null; }
    }

    // -------------------------- SQL Query (read-only) --------------------------

    public Task<QueryResultDto> QueryAsync(string sql, int maxRows, CancellationToken ct)
    {
        // SQL przez bezposredni SqlConnection (nie Sfera) - Sfera.Baza.PolaczenieAdoNet
        // zwraca SqlConnection wrapped jako ComObject i dynamic binder nie widzi metod
        // (CreateCommand etc nie sa bindable). Connection string budujemy z opcji
        // Subiekta - te same dane co Sfera uzywa do logowania.
        return Task.Run(() =>
        {
            var connStr = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder
            {
                DataSource = _options.Server,
                InitialCatalog = _options.Database,
                UserID = _options.DbUser,
                Password = _options.DbPassword,
                TrustServerCertificate = true,
                ConnectTimeout = 10,
            }.ToString();

            using var conn = new Microsoft.Data.SqlClient.SqlConnection(connStr);
            conn.Open();

            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.CommandTimeout = 30;

            using var reader = cmd.ExecuteReader();
            var columns = new List<string>(reader.FieldCount);
            for (int i = 0; i < reader.FieldCount; i++)
            {
                columns.Add(reader.GetName(i));
            }

            var rows = new List<IReadOnlyList<object?>>();
            int count = 0;
            while (reader.Read())
            {
                if (count >= maxRows)
                {
                    return new QueryResultDto(columns, rows, true);
                }
                var row = new object?[reader.FieldCount];
                for (int i = 0; i < reader.FieldCount; i++)
                {
                    row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                }
                rows.Add(row);
                count++;
            }

            return new QueryResultDto(columns, rows, false);
        }, ct);
    }

    // -------------------------- Single FV lookup + retro PDF --------------------------

    public Task<InvoiceQueryItemDto?> FindInvoiceByIdAsync(long subiektId, CancellationToken ct)
    {
        return RunOnStaAsync<InvoiceQueryItemDto?>(() =>
        {
            try
            {
                dynamic dok = Session.SuDokumentyManager.WczytajDokument(subiektId);
                try
                {
                    return MapDokumentToQueryItem(dok);
                }
                finally
                {
                    try { dok.Zamknij(); } catch { /* best-effort */ }
                }
            }
            catch (Exception ex)
            {
                // Sfera rzuca COMException dla nieistniejącego ID - ale tak samo przy padnietej sesji.
                // Sonda rozstrzyga: sesja martwa -> SferaUnavailableException (503, klucz idempotencji
                // NIE jest kasowany); sesja OK -> null (404 / replay: dokument usuniety).
                if (!IsSessionAlive())
                {
                    throw new SferaUnavailableException($"Sesja Sfery niedostepna przy odczycie dokumentu {subiektId} - ponow pozniej.", ex);
                }
                _logger.LogInformation(ex, "FindInvoiceById: dokument {Id} nie znaleziony", subiektId);
                return null;
            }
        }, ct);
    }

    /// <summary>
    /// Rewizje FS/KFS (v0.21.2; spec docs/superpowers/specs/2026-10-13-invoice-revision-fs-kfs-design.md §6): read-only SQL POZA STA
    /// (jak PingSqlAsync): treści adresu historycznego (adr_Historia) Sfera nie wystawia, a numer KSeF z ksef_NumerKSeF, tabela VAT i pozycje
    /// z nazwą towaru dla całej listy idą jednym zapytaniem zamiast enumeracji COM per dokument. Jedno polecenie na partię
    /// (nagłówek, pozycje, VAT - NextResult), READ COMMITTED. Wyjątek propaguje - fail-soft (revision=null) robi InvoicesController.
    /// </summary>
    public async Task<IReadOnlyDictionary<long, string?>> GetInvoiceRevisionsAsync(IReadOnlyCollection<long> subiektIds, CancellationToken ct)
    {
        if (subiektIds.Count == 0) return new Dictionary<long, string?>();

        // ConnectTimeout 5 s jak PingSqlAsync: nieudane NAWIĄZANIE połączenia (padnięty SQL) kosztuje GET /invoices/{id} do ~5 s, kolejne próby
        // w oknie blokady puli kończą się od razu. Odczyt na otwartym połączeniu ogranicza osobno CommandTimeout (15 s na polecenie/partię).
        var connStr = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(SqlConnStr()) { ConnectTimeout = 5 }.ToString();
        await using var conn = new Microsoft.Data.SqlClient.SqlConnection(connStr);
        await conn.OpenAsync(ct);
        return await InvoiceRevision.ReadAllAsync(subiektIds, (batch, token) => ReadInvoiceRevisionBatchAsync(conn, batch, token), ct);
    }

    // Trzy SELECT-y bez wspólnej migawki - ŚWIADOMIE (Greptile PR #22): REPEATABLE READ/SERIALIZABLE trzymałyby blokady na bazie Subiekta
    // (operatorzy w GUI), SNAPSHOT/RCSI wymagają opcji bazy klienta, a jedno zapytanie pod READ COMMITTED (blokady zwalniane per wiersz) też
    // nie daje spójności między tabelami. Zapis w trakcie odczytu dokłada najwyżej jedno odświeżenie PDF; pominięcie tylko przy późniejszym
    // cofnięciu części zmian (kontrakt §3.8, spec §6.3 - symulacja wyczerpująca).
    private static async Task<InvoiceRevisionRows> ReadInvoiceRevisionBatchAsync(Microsoft.Data.SqlClient.SqlConnection conn, long[] batch, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = InvoiceRevisionSql.Build(batch.Length);
        cmd.CommandTimeout = 15;
        for (int i = 0; i < batch.Length; i++)
        {
            // dok_Id/ob_DokHanId/vt_DokId to int; id spoza zakresu = OverflowException → fail-soft w kontrolerze.
            cmd.Parameters.Add(InvoiceRevisionSql.ParameterName(i), System.Data.SqlDbType.Int).Value = checked((int)batch[i]);
        }

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await InvoiceRevision.ReadResultSetsAsync(reader, ct);
    }

    // ----------------------------- Receipt detail / PATCH (v0.21.0) -----------------------------
    // Spec docs/specs/2026-10-11-receipts-edit-pz-0.21-design.md §5.4. Decyzje (revision, komparator, klasyfikacja, Decide) w ReceiptEdit.cs -
    // wspólne z Fake; tu wyłącznie COM (STA, RCW) i read-only SQL (fail-soft). Pierwszy SetComProperty otwiera lock Sfery na dokumencie
    // (CHM start_FAQ „Blokowanie obiektów": 0x80040F19 przy kolizji z GUI) - dlatego TrySet jest tu ZAKAZANY (połknąłby odmowę).

    private sealed record ReceiptLoad(
        ReceiptStateSnapshot Snapshot, long SubiektId, string Number, int DokTyp, string? IssueDate, long? ContractorId,
        string? ContractorNip, string? ContractorName, decimal? Net, decimal? Vat, decimal? Gross, string? Uwagi,
        long? LinkedId, string? LinkedNumber, bool? SferaCanEdit, int? BookingStatus,
        IReadOnlyDictionary<long, (string? Symbol, string? Name, decimal? ValueNet, decimal? ValueGross)> Presentation);

    private sealed record ReceiptSqlFacts(int? MagId, bool? StatusBlok, string? LinkedType,
        IReadOnlyDictionary<long, (string? Ean, string? Symbol)> Products, IReadOnlyList<StockRow> Stock);

    public Task<ReceiptDetailDto?> GetReceiptDetailAsync(long subiektId, CancellationToken ct)
    {
        return RunOnStaAsync<ReceiptDetailDto?>(() =>
        {
            object? dok = null;
            ReceiptLoad load;
            try
            {
                (dok, load) = LoadReceiptSnapshot(subiektId);
            }
            catch (ReceiptEditException ex) when (ex.Reason == ReceiptEditError.NotFound)
            {
                return null;
            }
            finally
            {
                if (dok is not null) TryClose(dok);
            }
            var sql = ReadReceiptSqlFactsSoft(load, out var warnings);
            return BuildReceiptDetail(load, sql, warnings);
        }, ct);
    }

    public Task<ReceiptDetailDto> UpdateReceiptHeaderAsync(long subiektId, string originalNumber, string? expectedRevision, CancellationToken ct)
    {
        return RunMutationOnStaAsync(() => UpdateReceiptHeaderCore(subiektId, originalNumber, expectedRevision), ct);
    }

    /// <summary>
    /// [STA] PATCH nagłówka: guardy (typ, unieważniony, expected_revision) → no-op → Modify (SetComProperty = lock) → Save (Zapisz) →
    /// CloseVerified → ReadBack (świeży WczytajDokument, komparator po ob_Id) → ReceiptEditOutcome.Decide. Kod HTTP po Zapisz
    /// powstaje WYŁĄCZNIE z odczytu kontrolnego (kod = dowód o skutku).
    /// </summary>
    private ReceiptDetailDto UpdateReceiptHeaderCore(long id, string value, string? expectedRevision)
    {
        var (dok, load) = LoadReceiptSnapshot(id);
        var before = load.Snapshot;
        var intended = before with { OriginalNumber = value };
        object? sessionBefore = (object?)_subiekt;
        Exception? saveEx = null;
        bool closeConfirmed = false;
        bool saveAttempted = false;
        try
        {
            if (load.DokTyp != DokTyp.PZ)
            {
                throw Enrich(new ReceiptEditException(ReceiptEditError.NotAReceipt,
                    $"Dokument {id} nie jest PZ (dok_Typ={load.DokTyp}) - PATCH obsluguje tylko PZ.",
                    details: new { document_type = DokTyp.NameOrUnknown(load.DokTyp) }), load);
            }
            if (before.Status == DuplicateScan.StatusAnulowany)
            {
                throw Enrich(new ReceiptEditException(ReceiptEditError.Cancelled, $"PZ {id} jest uniewazniony (dok_Status=2) - edycja niemozliwa."), load);
            }
            string currentRevision = ReceiptRevision.Compute(before);
            if (expectedRevision is not null && !string.Equals(expectedRevision, currentRevision, StringComparison.Ordinal))
            {
                throw Enrich(new ReceiptEditException(ReceiptEditError.RevisionMismatch,
                    "expected_revision nie zgadza sie z biezacym stanem PZ - pobierz GET i zdecyduj ponownie.") { CurrentRevision = currentRevision }, load);
            }
            if (string.Equals(value, before.OriginalNumber, StringComparison.Ordinal))
            {
                _logger.LogInformation("PATCH PZ {Id}: NumerOryginalny bez zmian (no-op, bez locka)", id);
                var sqlNoop = ReadReceiptSqlFactsSoft(load, out var w0);
                return BuildReceiptDetail(load, sqlNoop, w0);
            }

            _logger.LogInformation("PATCH PZ {Id}: NumerOryginalny len={Len} sha8={Sha} revision={Rev} phase=Modify", id, value.Length, Sha8(value), currentRevision);
            try
            {
                SetComProperty(dok, "NumerOryginalny", value);
            }
            catch (Exception ex)
            {
                var (hr, msg) = ReceiptSaveFailureClassifier.Describe(ex);
                _logger.LogWarning(ex, "PATCH PZ {Id}: SetComProperty(NumerOryginalny) rzucil HRESULT={Hr} msg={Msg} phase=Modify - nic nie zapisano", id, ReceiptEditException.HresultText(hr), msg);
                throw Enrich(ReceiptEditOutcome.Decide(ReceiptSavePhase.Modify, ex, null, true, false, null)!, load);
            }

            saveAttempted = true;
            try
            {
                ((dynamic)dok).Zapisz();
                _logger.LogInformation("PATCH PZ {Id}: Zapisz() OK phase=Save", id);
            }
            catch (Exception ex)
            {
                saveEx = ex;
                var (hr, msg) = ReceiptSaveFailureClassifier.Describe(ex);
                _logger.LogError(ex, "PATCH PZ {Id}: Zapisz() rzucil HRESULT={Hr} msg={Msg} phase=Save - decyzja po odczycie kontrolnym", id, ReceiptEditException.HresultText(hr), msg);
            }
        }
        finally
        {
            // Lock Sfery zwalniany ZAWSZE (takze przy wyjatku z guardow); wynik Zamknij liczy sie tylko po probie zapisu.
            closeConfirmed = CloseVerified(dok);
        }

        bool sessionReset = !ReferenceEquals((object?)_subiekt, sessionBefore);
        ReceiptStateMatch? match = null;
        bool? existsAfter = null;
        ReceiptLoad? afterLoad = null;
        if (!sessionReset)
        {
            object? dok2 = null;
            try
            {
                (dok2, afterLoad) = LoadReceiptSnapshot(id);
                match = ReceiptStateComparer.Compare(before, intended, afterLoad.Snapshot);
                existsAfter = true;
            }
            catch (ReceiptEditException ex) when (ex.Reason == ReceiptEditError.NotFound)
            {
                existsAfter = false;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "PATCH PZ {Id}: odczyt kontrolny padl phase=ReadBack - wynik nieznany", id);
                match = null;
                sessionReset = !ReferenceEquals((object?)_subiekt, sessionBefore);
            }
            finally
            {
                if (dok2 is not null) TryClose(dok2);
            }
        }

        var decision = ReceiptEditOutcome.Decide(saveEx is not null ? ReceiptSavePhase.Save : ReceiptSavePhase.ReadBack,
            saveEx, match, closeConfirmed, sessionReset, existsAfter);
        if (decision is not null)
        {
            _logger.LogWarning("PATCH PZ {Id}: decyzja {Reason} ({Lock}) saveAttempted={Attempted} match={Match} close={Close} reset={Reset} exists={Exists}",
                id, decision.Reason, decision.LockReason, saveAttempted, match, closeConfirmed, sessionReset, existsAfter);
            throw Enrich(decision, afterLoad ?? load);
        }
        if (saveEx is not null)
        {
            _logger.LogWarning("PATCH PZ {Id}: Zapisz rzucil, ale odczyt kontrolny = stan docelowy - 200", id);
        }
        var sqlAfter = ReadReceiptSqlFactsSoft(afterLoad!, out var warnings);
        return BuildReceiptDetail(afterLoad!, sqlAfter, warnings);
    }

    /// <summary>
    /// [STA] Wczytanie + snapshot (bez locka - same odczyty). Wyjątek WczytajDokument: martwa sesja → SferaUnavailableException;
    /// żywa → Dokumenty.Istnieje(id): false → NotFound (404 TYLKO przy pozytywnym braku), true/wyjątek → ReadFailed (502).
    /// Uchwyt dokumentu zwraca do wołającego (TryClose/CloseVerified po stronie wołającego).
    /// </summary>
    private (object Dok, ReceiptLoad Load) LoadReceiptSnapshot(long id)
    {
        object? dok;
        try
        {
            dok = (object?)Session.SuDokumentyManager.WczytajDokument(id);
        }
        catch (Exception ex)
        {
            throw ClassifyLoadFailure(id, ex);
        }
        if (dok is null)
        {
            throw ClassifyLoadFailure(id, null);
        }

        try
        {
            return (dok, ReadReceipt(dok, id));
        }
        catch (ReceiptEditException)
        {
            TryClose(dok);
            throw;
        }
        catch (Exception ex)
        {
            TryClose(dok);
            var inner = ReceiptSaveFailureClassifier.Unwrap(ex);
            throw new ReceiptEditException(ReceiptEditError.ReadFailed,
                $"Odczyt atrybutow dokumentu {id} padl przy zywej sesji: {inner.Message} - ponow pozniej.", inner: ex);
        }
    }

    // Sonda sesji -> Istnieje (checked: BridgeIds gwarantuje 1..int.MaxValue) -> NotFound/ReadFailed: logika w ReceiptLoadFailure (testy adaptera).
    private Exception ClassifyLoadFailure(long id, Exception? ex)
        => ReceiptLoadFailure.Classify(id, ex, IsSessionAlive, () => Convert.ToBoolean((object)Session.Dokumenty.Istnieje(checked((int)id))));

    // [STA] Snapshot chroniony przez ReceiptSnapshotReader (adapter na delegatach: wyjatek albo null w polu wymaganym = ReadFailed, nic nie jest
    // podstawiane - Codex r4 #1, klasa N4/N7); pola prezentacyjne (kontrahent, kwoty, data, MoznaEdytowac, StatusKsiegowyDokumentu, symbol/nazwa/
    // wartosci pozycji) TryRead -> null. Prezentacja pozycji zbierana w kolejnosci enumeracji i mapowana po indeksie na snapshot.Items.
    private ReceiptLoad ReadReceipt(object dok, long id)
    {
        var presentation = new List<(string? Symbol, string? Name, decimal? ValueNet, decimal? ValueGross)>();
        var read = ReceiptSnapshotReader.Read(id, name => ReadRequiredCom(dok, name), () =>
        {
            object? pozycje = (object?)((dynamic)dok).Pozycje;
            return pozycje is null ? null : EnumerateReceiptPositions(pozycje, presentation);
        });

        int? booking = TryReadInt32(dok, "StatusKsiegowyDokumentu");
        string? linkedNumber = read.LinkedId is null ? null : TryReadString(dok, "DoDokumentuNumerPelny");
        bool? canEdit = TryReadBool(dok, "MoznaEdytowac");
        string? issueDate = TryReadDateString(dok, "DataWystawienia");
        long? contractorId = TryReadInt64(dok, "KontrahentId");
        var (net, vat, gross) = ReadTotals(dok);
        var (nip, nazwa) = contractorId is { } cid ? ReadContractorNipName(cid, nameof(ReadReceipt)) : (null, null);

        var byPosition = new Dictionary<long, (string? Symbol, string? Name, decimal? ValueNet, decimal? ValueGross)>();
        for (int i = 0; i < read.Snapshot.Items.Count && i < presentation.Count; i++)
        {
            byPosition[read.Snapshot.Items[i].PositionId] = presentation[i];
        }
        var snapshot = read.Snapshot with { BookingStatus = booking };
        return new ReceiptLoad(snapshot, id, read.Number, read.DokTyp, issueDate, contractorId, nip, nazwa, net, vat, gross, read.Uwagi,
            read.LinkedId, linkedNumber, canEdit, booking, byPosition);
    }

    /// <summary>
    /// [STA] Element(1..Liczba) z wlasnoscia RCW: kazdy SuPozycja zwalniany po zuzyciu akcesora przez reader (yield w try/finally), kolekcja
    /// w finally. Prezentacja (TryRead) zbierana PRZED oddaniem akcesora. Brak Element(i)/Liczba = wyjatek (reader -> ReadFailed), nie pominiecie.
    /// </summary>
    private static IEnumerable<Func<string, object?>> EnumerateReceiptPositions(object pozycje,
        List<(string? Symbol, string? Name, decimal? ValueNet, decimal? ValueGross)> presentation)
    {
        try
        {
            int count = Convert.ToInt32(ReadRequiredCom(pozycje, "Liczba") ?? throw new InvalidOperationException("Pozycje.Liczba zwrocilo null"));
            for (int i = 1; i <= count; i++)
            {
                object poz = (object?)((dynamic)pozycje).Element(i) ?? throw new InvalidOperationException($"Pozycje.Element({i}) zwrocilo null");
                try
                {
                    presentation.Add((TryReadString(poz, "TowarSymbol"), TryReadString(poz, "TowarNazwa"),
                        TryReadDecimal(poz, "WartoscNettoPoRabacie"), TryReadDecimal(poz, "WartoscBruttoPoRabacie")));
                    yield return name => ReadRequiredCom(poz, name);
                }
                finally
                {
                    try { Marshal.ReleaseComObject(poz); } catch { /* cleanup */ }
                }
            }
        }
        finally
        {
            try { Marshal.ReleaseComObject(pozycje); } catch { /* cleanup */ }
        }
    }

    private static string KindName(ReceiptItemKind kind) => kind switch
    {
        ReceiptItemKind.Product => "product",
        ReceiptItemKind.Service => "service",
        ReceiptItemKind.OneOffService => "one_off_service",
        ReceiptItemKind.Package => "package",
        ReceiptItemKind.Bundle => "bundle",
        ReceiptItemKind.Suggestion => "suggestion",
        _ => "unknown",
    };

    // Read-only SQL (wlasny SqlConnection jak FetchDuplicateCandidates): dok_MagId, dok_StatusBlok, typ dokumentu powiazanego,
    // EAN/symbol towarow pozycji, agregaty dok_MagRuch (fakty rozchodu). Kolumny potwierdzone na prod 1.89 (sonda S6 2026-10-11).
    private ReceiptSqlFacts ReadReceiptSqlFacts(ReceiptLoad load)
    {
        using var conn = new Microsoft.Data.SqlClient.SqlConnection(SqlConnStr());
        conn.Open();

        int? magId = null; bool? blok = null; string? linkedType = null;
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT d.dok_MagId, d.dok_StatusBlok, l.dok_Typ AS linked_typ FROM dok__Dokument d "
                            + "LEFT JOIN dok__Dokument l ON l.dok_Id = d.dok_DoDokId WHERE d.dok_Id = @id";
            cmd.CommandTimeout = 10;
            cmd.Parameters.AddWithValue("@id", load.SubiektId);
            using var r = cmd.ExecuteReader();
            if (r.Read())
            {
                magId = r["dok_MagId"] is DBNull ? null : Convert.ToInt32(r["dok_MagId"]);
                blok = r["dok_StatusBlok"] is DBNull ? null : Convert.ToBoolean(r["dok_StatusBlok"]);
                linkedType = r["linked_typ"] is DBNull ? null : DokTyp.NameOrUnknown(Convert.ToInt32(r["linked_typ"]));
            }
        }

        var products = new Dictionary<long, (string? Ean, string? Symbol)>();
        var stock = new List<StockRow>();
        var ids = load.Snapshot.Items.Select(i => i.PositionId).Distinct().ToList();
        if (ids.Count > 0)
        {
            string inList = string.Join(",", ids.Select((_, i) => "@p" + i));
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT p.ob_Id, t.tw_PodstKodKresk, t.tw_Symbol FROM dok_Pozycja p "
                                + $"LEFT JOIN tw__Towar t ON t.tw_Id = p.ob_TowId WHERE p.ob_Id IN ({inList})";
                cmd.CommandTimeout = 10;
                for (int i = 0; i < ids.Count; i++) cmd.Parameters.AddWithValue("@p" + i, ids[i]);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    string? ean = r["tw_PodstKodKresk"] is DBNull ? null : (r["tw_PodstKodKresk"] as string)?.Trim();
                    string? symbol = r["tw_Symbol"] is DBNull ? null : (r["tw_Symbol"] as string)?.Trim();
                    products[Convert.ToInt64(r["ob_Id"])] = (string.IsNullOrEmpty(ean) ? null : ean, string.IsNullOrEmpty(symbol) ? null : symbol);
                }
            }
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT mr_PozId, SUM(mr_Ilosc) AS ilosc, SUM(mr_Pozostalo) AS pozostalo, COUNT(*) AS n "
                                + $"FROM dok_MagRuch WHERE mr_PozId IN ({inList}) GROUP BY mr_PozId";
                cmd.CommandTimeout = 10;
                for (int i = 0; i < ids.Count; i++) cmd.Parameters.AddWithValue("@p" + i, ids[i]);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    stock.Add(new StockRow(Convert.ToInt64(r["mr_PozId"]), Convert.ToDecimal(r["ilosc"]), Convert.ToDecimal(r["pozostalo"]), Convert.ToInt32(r["n"])));
                }
            }
        }
        return new ReceiptSqlFacts(magId, blok, linkedType, products, stock);
    }

    // Fail-soft: GET i odpowiedz PATCH nie zaleza od SqlClienta - brak faktow = null + warning SQL_FACTS_UNAVAILABLE.
    private ReceiptSqlFacts? ReadReceiptSqlFactsSoft(ReceiptLoad load, out List<string> warnings)
    {
        warnings = new List<string>();
        try
        {
            return ReadReceiptSqlFacts(load);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "ReceiptDetail {Id}: fakty SQL niedostepne (fail-soft)", load.SubiektId);
            warnings.Add("SQL_FACTS_UNAVAILABLE");
            return null;
        }
    }

    private static ReceiptDetailDto BuildReceiptDetail(ReceiptLoad load, ReceiptSqlFacts? sql, List<string> warnings)
    {
        IReadOnlyDictionary<long, StockFact?> facts = new Dictionary<long, StockFact?>();
        if (sql is not null)
        {
            var (f, inconsistent) = ReceiptStockFacts.FromRows(sql.Stock, load.Snapshot);
            facts = f;
            if (inconsistent) warnings.Add("STOCK_FACTS_INCONSISTENT");
        }

        var items = load.Snapshot.Items.OrderBy(i => i.Lp).Select(i =>
        {
            facts.TryGetValue(i.PositionId, out var fact);
            load.Presentation.TryGetValue(i.PositionId, out var pres);
            (string? Ean, string? Symbol) prod = default;
            sql?.Products.TryGetValue(i.PositionId, out prod);
            return new ReceiptItemDto(i.PositionId, i.Lp, i.ProductId, prod.Ean, prod.Symbol ?? pres.Symbol, pres.Name, KindName(i.Kind),
                i.Quantity, i.Unit, i.QuantityInStockUnits, i.UnitPriceNet, i.DiscountPercent, i.VatRate, pres.ValueNet, pres.ValueGross,
                fact?.IssuedStockUnits, fact?.IssuedQuantity);
        }).ToList();

        var linked = load.LinkedId is { } lid
            ? new[] { new LinkedDocumentDto("linked", sql?.LinkedType, lid, load.LinkedNumber) }
            : Array.Empty<LinkedDocumentDto>();
        var reasons = ReceiptEditability.Reasons(load.DokTyp, load.Snapshot.Status, sql?.StatusBlok, load.BookingStatus, load.LinkedId, load.SferaCanEdit);

        return new ReceiptDetailDto(
            SubiektId: load.SubiektId, Number: load.Number, Type: DokTyp.NameOrUnknown(load.DokTyp), IssueDate: load.IssueDate,
            ContractorId: load.ContractorId, ContractorNip: load.ContractorNip, ContractorName: load.ContractorName,
            NetAmount: load.Net, VatAmount: load.Vat, GrossAmount: load.Gross, Notes: load.Uwagi,
            OriginalNumber: load.Snapshot.OriginalNumber, ExternalReference: ReceiptEditFields.ExtractExternalReference(load.Uwagi),
            WarehouseId: sql?.MagId, Status: load.Snapshot.Status, BookingStatus: load.BookingStatus, PeriodLocked: sql?.StatusBlok,
            LinkedDocuments: linked, Editability: new ReceiptEditabilityDto(load.SferaCanEdit, reasons),
            Revision: ReceiptRevision.Compute(load.Snapshot), Items: items, Warnings: warnings);
    }

    private static ReceiptEditException Enrich(ReceiptEditException ex, ReceiptLoad load)
    {
        ex.SferaCanEdit = load.SferaCanEdit;
        ex.LinkedDocuments = load.LinkedId is { } lid ? new[] { new LinkedDocumentDto("linked", null, lid, load.LinkedNumber) } : Array.Empty<LinkedDocumentDto>();
        return ex;
    }

    /// <summary>
    /// [STA] Zamknij + ReleaseComObject z RAPORTEM wyniku (ReceiptCloseGuard; TryClose polyka blad). Porazka = dokument MUTOWANY mogl zostac z lockiem
    /// w sesji → licznik + ResetSessionOnSta OD RAZU (Codex r4 #2): biezace zadanie dostaje 502 przez sessionReset (bez odczytu kontrolnego starym
    /// uchwytem), kolejne otwiera sesje od nowa.
    /// </summary>
    private bool CloseVerified(object? dok)
    {
        if (dok is null) return false;
        bool ok = ReceiptCloseGuard.CloseVerified(
            () => ((dynamic)dok).Zamknij(),
            () => Marshal.ReleaseComObject(dok),
            () =>
            {
                _consecutiveCloseFailures++;
                _logger.LogError("Zamknij() PZ po edycji niepotwierdzone ({Count}/{Threshold}) - resetuje sesje Sfery (dokument mutowany, lock moze wisiec)",
                    _consecutiveCloseFailures, CloseFailureThreshold);
                ResetSessionOnSta();
                _consecutiveCloseFailures = 0;
            },
            _logger);
        if (ok) _consecutiveCloseFailures = 0;
        return ok;
    }

    private static object? ReadRequiredCom(object target, string propName)
    {
        object? raw = target.GetType().InvokeMember(propName,
            BindingFlags.GetProperty | BindingFlags.Instance | BindingFlags.Public,
            null, target, Array.Empty<object>());
        return raw is DBNull ? null : raw;
    }

    private static int? TryReadInt32(object target, string propName)
    {
        try
        {
            object? raw = target.GetType().InvokeMember(propName,
                BindingFlags.GetProperty | BindingFlags.Instance | BindingFlags.Public,
                null, target, Array.Empty<object>());
            return raw is null || raw is DBNull ? null : Convert.ToInt32(raw);
        }
        catch { return null; }
    }

    private static string Sha8(string value)
        => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)), 0, 4).ToLowerInvariant();

    public Task<byte[]?> GetInvoicePdfAsync(long subiektId, CancellationToken ct)
    {
        return RunOnStaAsync<byte[]?>(() =>
        {
            try
            {
                dynamic dok = Session.SuDokumentyManager.WczytajDokument(subiektId);
                try
                {
                    string? base64 = TryGeneratePdf(dok, subiektId);
                    return base64 == null ? null : Convert.FromBase64String(base64);
                }
                finally
                {
                    try { dok.Zamknij(); } catch { /* best-effort */ }
                }
            }
            catch (Exception ex)
            {
                _logger.LogInformation(ex, "GetInvoicePdf: dokument {Id} nie znaleziony albo PDF padł", subiektId);
                return null;
            }
        }, ct);
    }

    // -------------------------- Invoices --------------------------

    public Task<InvoiceResponseDto> CreateInvoiceAsync(InvoiceRequestDto request, CancellationToken ct)
    {
        return RunMutationOnStaAsync(() => CreateInvoiceCore(request), ct);
    }

    private InvoiceResponseDto CreateInvoiceCore(InvoiceRequestDto request)
    {
        // Anti-duplicate: jesli w Subiekcie juz jest FS z tym external_reference w Uwagach,
        // odmow wystawienia. Idempotency-Key cache w Bridge zalapie powtorzony request z tym
        // samym kluczem, ale jak klient wyśle ten sam payload pod innym kluczem (np. retry
        // z innym job ID, debug curl) - bez tej kontroli powstanie duplikat w ksiegowosci.
        // Fail-closed (v0.20.0): awaria skanu rzuca DuplicateCheckUnavailableException (503) - FS NIE powstaje.
        var existingFs = FindExistingDocumentByReference(request.ExternalReference, DokTyp.FS);
        if (existingFs is not null)
        {
            throw new DuplicateInvoiceException(existingFs.Id, existingFs.Number, request.ExternalReference);
        }

        // Magazyn dokumentu = magazyn roboczy sesji (Subiekt.MagazynId), ustawiany per request.
        // Per-pozycja SuPozycja.MagazynId (niżej) NIE zmienia dok_MagId na tym Subiekcie -
        // sprawdzone empirycznie 2026-06-06 (dok lądował na Głównym mimo MagazynId=N per pozycja).
        int? prevWarehouse = SetSessionWarehouse(request.WarehouseSubiektId);
        dynamic? fs = null;
        try
        {
            fs = Session.SuDokumentyManager.DodajFS();
            fs.LiczonyOdCenBrutto = true;

            long contractorId = ResolveOrCreateContractor(request.Contractor);
            fs.KontrahentId = contractorId;

            if (!request.Contractor.IsPerson)
            {
                // 1 = gtaFormaDokumentuFakturaKSeF (FormaDokumentuEnum). CELOWE: w Polsce
                // faktury B2B muszą być wystawiane jako KSeF. Bridge tylko oznacza formę -
                // samą wysyłkę do KSeF wykonuje operator w Subiekcie po sprawdzeniu
                // poprawności faktur. NIE zmieniać na 0 (tradycyjna).
                fs.FormaDokumentu = 1;
            }

            // Magazyn na FS ustawiamy PER POZYCJA (SuPozycja.MagazynId), NIE na dokumencie.
            // SuDokument.MagazynNadawczyId jest dla MM (przesuniec miedzymagazynowych),
            // dla FS rzuca COM NotImplementedException 0x80004001.
            int? perLineWarehouseId = request.WarehouseSubiektId;
            foreach (var line in request.Lines)
            {
                AddLineToDocument(fs, line.Ean, line.NameFallback, line.Quantity, line.Unit, line.UnitPriceGross, perLineWarehouseId);
            }

            if (request.Shipping.Include)
            {
                AddShippingLineToDocument(fs, request.Shipping);
            }

            ApplyPayment(fs, request.Payment);

            // Rozliczony = true SUCK ujemny efekt dla PlatnoscKredyt: Sfera widzi
            // PlatnoscPrzelewKwota=0 + Rozliczony=true i AUTOMATYCZNIE konwertuje
            // PlatnoscKredyt na PlatnoscPrzelew (z dokumentacji Sfery
            // SuDokument_PlatnoscPrzelewKwota.htm). FV ma wtedy "Zaplacono przelewem"
            // zamiast wybranej formy ("Allegro Pay").
            //
            // Dla kredytu kupieckiego (Allegro Pay) Rozliczony=false - Allegro splaci
            // kredyt po terminie. Dla Przelew/Gotowka/Karta - Rozliczony=true gdy
            // is_settled (klient zaplacil bezposrednio).
            bool isCredit = string.Equals(request.Payment.Attribute, "PlatnoscKredyt", StringComparison.Ordinal)
                || string.Equals(request.Payment.Attribute, "PlatnoscRaty", StringComparison.Ordinal);
            fs.Rozliczony = isCredit ? false : request.Payment.IsSettled;
            fs.Uwagi = BuildUwagiWithReference(request.Notes, request.ExternalReference);

            // issue_date / sale_date z requestu - wcześniej cicho ignorowane (audyt pkt 4).
            // Data sprzedaży FS to DataZakonczeniaDostawy (DataSprzedazy dotyczy tylko ZW/PA
            // wg pomocy Sfery). Set tylko gdy data inna niż dzisiejsza.
            SetDocumentDateIfBackdated(fs, "DataWystawienia", request.IssueDate);
            SetDocumentDateIfBackdated(fs, "DataZakonczeniaDostawy", request.SaleDate);

            fs.Zapisz();

            long subiektId = ToInt64(fs.Identyfikator);
            string number = (string)fs.NumerPelny;
            DateTimeOffset issuedAt = DateTimeOffset.UtcNow;
            _lastInvoiceAt = issuedAt;

            string? pdfBase64 = TryGeneratePdf(fs, subiektId);

            // Net/VAT po zapisaniu - Sfera wylicza bo LiczonyOdCenBrutto=true.
            // Brak WartoscBrutto po Zapisz() to zaskoczenie - FV jest w bazie ale czytanie pól
            // failuje (zmiana nazw w wersji Subiekta? błąd COM?). Lepszy hard fail niż zwracać
            // Laravel-owi totals z requestu, bo Subiekt mógł wyliczyć inaczej (mieszane VAT,
            // zaokrąglenia per pozycja).
            var totals = ReadDocumentTotalsOrThrow(fs, subiektId, number);

            return new InvoiceResponseDto(
                Id: $"sub_{subiektId}",
                SubiektId: subiektId,
                Number: number,
                IssuedAt: issuedAt,
                ContractorSubiektId: contractorId,
                Totals: totals,
                PdfUrl: null,
                PdfBase64: pdfBase64);
        }
        finally
        {
            TryClose(fs);
            RestoreSessionWarehouse(prevWarehouse);
        }
    }

    public Task<InvoiceResponseDto> CreateCorrectionAsync(
        long sourceSubiektId,
        InvoiceCorrectionRequestDto request,
        CancellationToken ct)
    {
        return RunMutationOnStaAsync(() => CreateCorrectionCore(sourceSubiektId, request), ct);
    }

    public Task<InvoiceResponseDto> CreateReceiptAsync(ReceiptIssueRequestDto request, CancellationToken ct)
    {
        return RunMutationOnStaAsync(() => CreateReceiptCore(request), ct);
    }

    public Task<TransferResponseDto> CreateTransferAsync(TransferRequestDto request, CancellationToken ct)
    {
        return RunMutationOnStaAsync(() => CreateTransferCore(request), ct);
    }

    public Task<SettlementResponseDto> CreateSettlementAsync(long documentSubiektId, SettlementCreateRequestDto request, CancellationToken ct)
    {
        return RunMutationOnStaAsync(() => CreateSettlementCore(documentSubiektId, request), ct);
    }

    public Task<SettlementStateResponseDto?> GetSettlementsAsync(long documentSubiektId, CancellationToken ct)
    {
        return RunOnStaAsync<SettlementStateResponseDto?>(() => GetSettlementsCore(documentSubiektId), ct);
    }

    public Task DeleteSettlementAsync(long documentSubiektId, long rozliczenieId, CancellationToken ct)
    {
        return RunOnStaAsync<bool>(() => { DeleteSettlementCore(documentSubiektId, rozliczenieId); return true; }, ct);
    }

    public Task<IReadOnlyList<BankOperationDto>> QueryBankOperationsAsync(BankOperationQueryRequestDto request, CancellationToken ct)
    {
        return RunOnStaAsync<IReadOnlyList<BankOperationDto>>(() => QueryBankOperationsCore(request, ct), ct);
    }

    public Task<IReadOnlyList<OpenReceivableDto>> QueryOpenReceivablesAsync(OpenReceivablesQueryRequestDto request, CancellationToken ct)
    {
        return RunOnStaAsync<IReadOnlyList<OpenReceivableDto>>(() => QueryOpenSettlementsCore(39, request, ct), ct);
    }

    public Task<IReadOnlyList<OpenReceivableDto>> QueryOpenPayablesAsync(OpenReceivablesQueryRequestDto request, CancellationToken ct)
    {
        return RunOnStaAsync<IReadOnlyList<OpenReceivableDto>>(() => QueryOpenSettlementsCore(40, request, ct), ct);
    }

    // Bank transactions (hb_Transakcja) - read-only SQL (hb_Transakcja nie jest wystawione przez Sfere).
    // Lecimy przez SqlConnection (jak QueryAsync), poza STA workerem (czysty SQL, zero COM).

    private string SqlConnStr() => new Microsoft.Data.SqlClient.SqlConnectionStringBuilder
    {
        DataSource = _options.Server,
        InitialCatalog = _options.Database,
        UserID = _options.DbUser,
        Password = _options.DbPassword,
        TrustServerCertificate = true,
        ConnectTimeout = 10,
    }.ToString();

    public Task<IReadOnlyList<BankTransactionDto>> QueryBankTransactionsAsync(BankTransactionQueryRequestDto request, CancellationToken ct)
    {
        return Task.Run<IReadOnlyList<BankTransactionDto>>(() =>
        {
            string? dirChar = string.Equals(request.Direction, "in", StringComparison.OrdinalIgnoreCase) ? "C"
                            : string.Equals(request.Direction, "out", StringComparison.OrdinalIgnoreCase) ? "D" : null;
            int limit = Math.Clamp(request.Limit > 0 ? request.Limit : 200, 1, 1000);

            var where = new List<string>();
            // "Do zaksiegowania" = bez linku I status NOWA/WSTEPNIE SKOJARZONA. Same IS NULL zwracalo tez linie
            // POMINIETE przez operatora (hb_Status=3), ktorych /book i tak odrzuca 422.
            if (request.UnbookedOnly) where.Add("t.hb_idOperacjiBankowej IS NULL AND t.hb_Status IN (0,4)");
            if (dirChar != null) where.Add("t.hb_Oznaczenie = @dir");
            if (IsIsoDate(request.From)) where.Add("t.hb_DataKsiegowania >= @from");
            if (IsIsoDate(request.To)) where.Add("t.hb_DataKsiegowania < DATEADD(day, 1, @to)");

            // Czysty passthrough surowych pol hb_Transakcja. rachunek_id/rachunek_numer = konto wyciagu przez
            // naglowek (LEFT JOIN - by NIE wyciac transakcji bez naglowka, np. recznie wprowadzonej). Surowe dane.
            string sql = "SELECT TOP (@limit) t.hb_IdTransakcji, t.hb_DataKsiegowania, t.hb_Kwota, t.hb_Oznaczenie, t.hb_Status, "
                       + "t.hb_Kontrahent, t.hb_RachKontrahent, t.hb_Tytul, t.hb_NrFaktury, t.hb_idOperacjiBankowej, "
                       + "n.hb_IdRachunku AS rachunek_id, n.hb_NumerRachunkuWyciagu AS rachunek_numer "
                       + "FROM hb_Transakcja t "
                       + "LEFT JOIN hb_NaglowekIStopka n ON n.hb_IdNaglowek = t.hb_IdNaglowekTr "
                       + (where.Count > 0 ? "WHERE " + string.Join(" AND ", where) + " " : "")
                       + "ORDER BY t.hb_DataKsiegowania DESC";

            using var conn = new Microsoft.Data.SqlClient.SqlConnection(SqlConnStr());
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.CommandTimeout = 30;
            cmd.Parameters.AddWithValue("@limit", limit);
            if (dirChar != null) cmd.Parameters.AddWithValue("@dir", dirChar);
            if (IsIsoDate(request.From)) cmd.Parameters.AddWithValue("@from", DateTime.ParseExact(request.From!, "yyyy-MM-dd", CultureInfo.InvariantCulture));
            if (IsIsoDate(request.To)) cmd.Parameters.AddWithValue("@to", DateTime.ParseExact(request.To!, "yyyy-MM-dd", CultureInfo.InvariantCulture));

            var list = new List<BankTransactionDto>();
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                string oz = r["hb_Oznaczenie"]?.ToString() ?? "";
                list.Add(new BankTransactionDto(
                    HbId: Convert.ToInt64(r["hb_IdTransakcji"]),
                    Date: r["hb_DataKsiegowania"] is DateTime d ? d.ToString("yyyy-MM-dd") : null,
                    Amount: r["hb_Kwota"] is DBNull ? 0m : Convert.ToDecimal(r["hb_Kwota"]),   // money NULL w schemacie
                    Direction: oz.Equals("C", StringComparison.OrdinalIgnoreCase) ? "in" : "out",
                    ContractorName: r["hb_Kontrahent"] as string,
                    ContractorAccount: r["hb_RachKontrahent"] as string,
                    Title: r["hb_Tytul"] as string,
                    InvoiceNumber: r["hb_NrFaktury"] == DBNull.Value ? null : r["hb_NrFaktury"].ToString(),
                    Booked: r["hb_idOperacjiBankowej"] != DBNull.Value,
                    BankOperationSubiektId: r["hb_idOperacjiBankowej"] != DBNull.Value ? Convert.ToInt64(r["hb_idOperacjiBankowej"]) : null,
                    RachunekId: r["rachunek_id"] != DBNull.Value ? Convert.ToInt64(r["rachunek_id"]) : null,
                    RachunekNumer: r["rachunek_numer"] == DBNull.Value ? null : r["rachunek_numer"].ToString(),
                    HbStatus: Convert.ToInt32(r["hb_Status"])));
            }
            return list;
        }, ct);
    }

    // -------------------------- Ksiegowanie przelewu (hb_Transakcja -> operacja bankowa BP/BW) --------------------------

    private sealed record HbTxForBooking(
        decimal? Kwota, DateTime? Data,
        DateTime? DataWaluty, string Oznaczenie, string? Tytul, long? ExistingOpId,
        long? RachunekId, long NaglowekId, int Status, string? Currency, string? NumerWyciagu);

    // Lock per hb_id - serializuje ksiegowanie tej samej transakcji w obrebie procesu (most jest jednoinstancyjny).
    // Bez tego dwa rownolegle requesty z ROZNYMI Idempotency-Key moglyby oba przejsc guard ExistingOpId i utworzyc 2 BP.
    private static readonly ConcurrentDictionary<long, SemaphoreSlim> _bookLocks = new();

    public async Task<BookResultDto> BookBankTransactionAsync(long hbId, long? contractorSubiektId, CancellationToken ct)
    {
        var gate = _bookLocks.GetOrAdd(hbId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            // 1. Odczyt transakcji (SQL, poza STA, ANULOWALNE - brak write). hb_Transakcja nie jest w Sferze.
            //    Schemat hb_ jest nieudokumentowany ale stabilny; gdyby kolumna zmienila nazwe, ten SELECT
            //    (nazwane kolumny) faila-fast czytelnym bledem zanim cokolwiek zapiszemy.
            var tx = await Task.Run(() => ReadHbTransactionForBooking(hbId), ct);
            if (tx is null) throw new BankBookingException(BookError.TransactionNotFound, $"hb_Transakcja {hbId} nie istnieje");

            // 2. Idempotent (stan): juz zaksiegowana -> zwroc istniejaca (NIE tworz drugiego BP).
            if (tx.ExistingOpId.HasValue)
            {
                _logger.LogInformation("Book: hb_id={HbId} juz zaksiegowana -> operacja {Op}", hbId, tx.ExistingOpId);
                return new BookResultDto(tx.ExistingOpId, hbId, Linked: true, AlreadyBooked: true, "Transakcja juz zaksiegowana");
            }

            if (!tx.RachunekId.HasValue)
                throw new BankBookingException(BookError.NoAccount, $"hb_Transakcja {hbId} nie ma powiazanego konta wyciagu (hb_NaglowekIStopka.hb_IdRachunku) - nie mozna zaksiegowac");

            // Guard kierunku: hb_Oznaczenie MUSI byc 'C' lub 'D'. Puste/nieznane -> NIE tworzymy BP po cichu.
            string oz = (tx.Oznaczenie ?? "").Trim().ToUpperInvariant();
            if (oz != "C" && oz != "D")
                throw new BankBookingException(BookError.InvalidDirection, $"hb_Transakcja {hbId} ma nieobslugiwane hb_Oznaczenie='{tx.Oznaczenie}' (oczekiwane C/D) - nie ksieguje");

            // Guard waluty (R7): wariant B obsluguje tylko PLN. Dla rachunku walutowego trigger tr_NzFinanse_OpBank
            // zrollowalby INSERT operacji (RAISERROR) - odrzucamy wczesniej z czytelnym bledem (fail-fast, bez BP).
            string cur = (tx.Currency ?? "PLN").Trim().ToUpperInvariant();
            if (cur != "PLN")
                throw new BankBookingException(BookError.ForeignAccount, $"hb_Transakcja {hbId}: rachunek wyciagu jest walutowy (rb_IdWaluty='{tx.Currency}'). Wariant B obsluguje tylko PLN.");

            // Guard statusu: ksiegujemy tylko NOWA(0)/WSTEPNIESKOJARZONA(4). Inne (2=SKOJARZONA z wyciagiem, 3=POMINIETA)
            // przy braku linku -> poza zakresem (nie nadpisujemy linii w nietypowym stanie).
            if (tx.Status != 0 && tx.Status != 4)
                throw new BankBookingException(BookError.UnsupportedStatus, $"hb_Transakcja {hbId} ma hb_Status={tx.Status} (oczekiwane 0/4) - nie ksieguje (linia w nietypowym stanie).");

            if (tx.Kwota is null || tx.Kwota.Value == 0m)
                throw new BankBookingException(BookError.InvalidAmount, $"hb_Transakcja {hbId} ma hb_Kwota={(tx.Kwota.HasValue ? "0" : "NULL")} - nie ksieguje operacji na 0.");

            // 2.5. Preflight sesji (spec W3): Subiekt offline PRZED pierwszym zapisem -> SferaUnavailableException
            //      (503 SUBIEKT_UNAVAILABLE, klient ponawia tym samym kluczem). Anulowalne - nic jeszcze nie zapisano.
            await RunOnStaAsync<bool>(() => { EnsureSessionForMutation(); return true; }, ct);

            // 3. SEKCJA KRYTYCZNA (NIEANULOWALNA): od DodajOperacjeBankowa/Zapisz az po link+rollback uzywamy
            //    CancellationToken.None. Inaczej timeout/cancel klienta po Zapisz() porzucilby nzfId -> orphan BP.
            //
            //    Journal (write-ahead): pending wpis z poprzedniej, przerwanej proby (smierc procesu miedzy Zapisz
            //    a UPDATE) + BP wciaz istnieje -> dokanczamy LINK zamiast tworzyc drugi BP (cichy orphan).
            long nzfId;
            long? pending = null;
            try { pending = await _journal.TryGetPendingBookingAsync(hbId, CancellationToken.None); }
            catch (Exception jex) { _logger.LogWarning(jex, "Book: odczyt journalu pending dla hb_id={HbId} padl - ide normalna sciezka", hbId); }
            bool pendingExists = false;
            if (pending.HasValue)
            {
                // Wyjatek z Istnieje (sesja Sfery jeszcze nie wstala po restarcie - DOKLADNIE okno po crashu) to NIE
                // "BP nie istnieje": wpis zostaje, klient ponawia (500 Internal = retry wg kontraktu).
                try { pendingExists = await RunOnStaAsync(() => (bool)Session.FinManager.Istnieje(pending.Value), CancellationToken.None); }
                catch (Exception ex)
                {
                    throw new BankBookingException(BookError.Internal,
                        $"Journal: nie mozna sprawdzic pending BP {pending} dla hb_id={hbId} (sesja Sfery?) - wpis zostaje, ponow pozniej.", ex);
                }
            }
            if (pendingExists)
            {
                nzfId = pending!.Value;
                _logger.LogWarning("Book: hb_id={HbId} ma pending BP {Op} z przerwanej proby - dokanczam link zamiast tworzyc nowy BP", hbId, nzfId);
            }
            else
            {
                if (pending.HasValue)
                {
                    _logger.LogInformation("Book: pending BP {Op} dla hb_id={HbId} juz nie istnieje - czyszcze journal", pending, hbId);
                    try { await _journal.DeletePendingBookingAsync(hbId, CancellationToken.None); } catch { /* best-effort */ }
                }
                _logger.LogInformation("Book: tworze BP hb_id={HbId} kwota={Kwota} oznaczenie={Oz} rb_Id={Rb} kontrahent={Kh}",
                    hbId, tx.Kwota, oz, tx.RachunekId, contractorSubiektId);
                nzfId = await RunOnStaAsync(() => CreateBankOperationCore(tx, contractorSubiektId), CancellationToken.None);
                try { await _journal.SavePendingBookingAsync(hbId, nzfId, CancellationToken.None); }
                catch (Exception jex) { _logger.LogError(jex, "Book: zapis journalu (hb_id={HbId} -> BP {Op}) padl - bez ochrony przed crashem w tym oknie", hbId, nzfId); }
            }

            // 4. Link raw UPDATE + rollback/wyscig w osobnej metodzie: KAZDY wyjatek po utworzeniu BP jest tam
            //    zlapany i sklasyfikowany (Internal po czystym rollbacku / Orphan z nzfId) - nic nie ucieka do
            //    catch-all kontrolera jako INTERNAL_ERROR (klient: "czysty" retry = drugi BP). Spec W1 pkt 4.
            return await LinkCreatedBankOperationAsync(hbId, tx, nzfId);
        }
        finally
        {
            gate.Release();
            // Bez tego slownik rosl bez konca (SemaphoreSlim per hb_id na czas zycia uslugi). Usuwamy TYLKO ten
            // egzemplarz i tylko gdy nikt nie czeka; ewentualny wyscig z nowym wpisem i tak lapie guard IS NULL w UPDATE.
            if (gate.CurrentCount == 1)
                _bookLocks.TryRemove(new KeyValuePair<long, SemaphoreSlim>(hbId, gate));
        }
    }

    /// <summary>
    /// Sekcja po utworzeniu BP (nzfId znany): raw UPDATE linku, sprawdzenie stanu, rollback, wyscig. Catch-all
    /// na koncu: wyjatek NIEPRZEWIDZIANY (nie BankBookingException) nie moze wyjsc jako INTERNAL_ERROR - klient
    /// traktuje go jak "czysty" blad i ponawia (= drugi BP). Niezmiennik: nigdy nie kasujemy BP, na ktory
    /// wskazuje hb_Transakcja - przed rollbackiem czytamy link.
    /// </summary>
    private async Task<BookResultDto> LinkCreatedBankOperationAsync(long hbId, HbTxForBooking tx, long nzfId)
    {
        try
        {
            // 4. RAW UPDATE - most domyka link transakcji wyciagu -> operacja (Sfera nie wystawia API hb_).
            //    Atomowy guard IS NULL: @@ROWCOUNT==1 = ustawilismy link; ==0 = ktos juz powiazal (operator GUI/wyscig).
            int rows;
            try
            {
                rows = await Task.Run(() => LinkHbToOperation(hbId, tx.NaglowekId, nzfId), CancellationToken.None);
            }
            catch (Exception ex)
            {
                // UPDATE i SELECT @@ROWCOUNT ida jednym batchem w autocommit: wyjatek przy ODBIORZE wyniku (timeout,
                // zerwane polaczenie) NIE znaczy, ze UPDATE sie nie wykonal. Cofniecie BP przy zapisanym linku
                // = martwy hb_idOperacjiBankowej (kolejny /book: already_booked z nieistniejaca operacja).
                _logger.LogError(ex, "Book: raw UPDATE hb_Transakcja padl po utworzeniu BP {Op} (hb_id={HbId}) - sprawdzam stan linku", nzfId, hbId);
                long? linkNow;
                try { linkNow = await Task.Run(() => ReadHbLink(hbId), CancellationToken.None); }
                catch (Exception rex)
                {
                    // Stan NIEZNANY - nie cofamy BP (orphan z 500 jest bezpieczniejszy niz martwy link).
                    _logger.LogError(rex, "Book: odczyt stanu linku hb_id={HbId} padl - NIE cofam BP {Op}", hbId, nzfId);
                    throw new BankBookingException(BookError.Orphan,
                        $"Raw UPDATE padl i nie mozna odczytac stanu linku hb_id={hbId} - BP {nzfId} NIE cofniety (stan nieznany). Sprawdz hb_idOperacjiBankowej recznie.", ex, bankOperationSubiektId: nzfId);
                }
                if (linkNow == nzfId)
                {
                    _logger.LogWarning("Book: UPDATE wykonal sie mimo wyjatku (link hb_id={HbId} -> BP {Op}) - sukces", hbId, nzfId);
                    rows = 1;
                }
                else if (linkNow is null)
                {
                    if (await TryRollbackBp(nzfId, hbId))
                        throw new BankBookingException(BookError.Internal,
                            $"Raw UPDATE hb_Transakcja padl po utworzeniu BP (hb_id={hbId}) - BP cofniety, mozna ponowic.", ex);
                    throw new BankBookingException(BookError.Orphan,
                        $"Raw UPDATE padl, a rollback BP {nzfId} padl - ORPHAN (operacja bez linku, hb_id={hbId}). Usun operacje recznie w module Bankowosc.", ex, bankOperationSubiektId: nzfId);
                }
                else
                {
                    rows = 0; // ktos inny zalinkowal - sciezka wyscigu ponizej (cofa nasz BP, zwraca zwyciezce)
                }
            }

            if (rows == 1)
            {
                try { await _journal.DeletePendingBookingAsync(hbId, CancellationToken.None); } catch { /* best-effort */ }
                _logger.LogInformation("Book OK: hb_id={HbId} -> BP {Op} (powiazany raw UPDATE)", hbId, nzfId);
                return new BookResultDto(nzfId, hbId, Linked: true, AlreadyBooked: false, null);
            }

            // @@ROWCOUNT > 1 jest NIEMOZLIWE (hb_IdTransakcji = PK CLUSTERED). Gdyby jednak: UPDATE ma WHERE po hb_id,
            //   wiec link na NASZ nzfId JEST ustawiony (na >1 wierszach = schema drift). NIE cofamy BP - kasacja BP,
            //   na ktory wskazuje hb_idOperacjiBankowej, dawalaby martwy link (kolejny /book: already_booked z
            //   nieistniejaca operacja). Orphan z id -> reczna diagnoza (przeglad F2, 2026-09-29).
            if (rows > 1)
            {
                _logger.LogError("Book: hb_id={HbId} raw UPDATE @@ROWCOUNT={Rows} (>1, niemozliwe przy PK!) - link ustawiony, NIE cofam BP {Op}", hbId, rows, nzfId);
                throw new BankBookingException(BookError.Orphan,
                    $"Raw UPDATE @@ROWCOUNT={rows} (>1 - nieoczekiwane przy PK, mozliwy schema drift, hb_id={hbId}) - link na BP {nzfId} ustawiony, BP NIE cofniety. Sprawdz recznie hb_Transakcja i operacje w module Bankowosc.",
                    bankOperationSubiektId: nzfId);
            }

            // rows == 0: linia powiazana LUB status zmieniony (operator w module Bankowosc / wyscig) miedzy naszym
            //   odczytem a UPDATE. Guard "IS NULL AND hb_Status IN(0,4)" ochronil przed nadpisaniem cudzego linku.
            //   Cofamy NASZ swiezy BP. (Replay tym samym kluczem po ORPHANie jest BENIGNY: guard IS NULL gwarantuje
            //   brak podwojnego LINKU - co najwyzej powstaje 2. NIEpowiazany BP, ktory i tak wymaga recznej kasacji
            //   jak pierwotny orphan; ZERO podwojnego rozliczenia. Szczegoly w planie sekcja 8/R1.)
            _logger.LogWarning("Book: hb_id={HbId} raw UPDATE @@ROWCOUNT=0 (linia juz powiazana/status zmieniony rownolegle) - sprawdzam zwyciezce", hbId);

            // NIEZMIENNIK: nigdy nie kasujemy BP, na ktory wskazuje hb_Transakcja. Zwyciezce czytamy PRZED
            // rollbackiem - przy BP adoptowanym z journalu rownolegly request mogl wlasnie zalinkowac TEN SAM nzfId.
            long? winner;
            try { winner = await Task.Run(() => ReadHbLink(hbId), CancellationToken.None); }
            catch (Exception ex)
            {
                throw new BankBookingException(BookError.Orphan,
                    $"Wyscig @@ROWCOUNT=0 i nie mozna odczytac stanu linku hb_id={hbId} - BP {nzfId} NIE cofniety (stan nieznany). Sprawdz hb_idOperacjiBankowej recznie.", ex, bankOperationSubiektId: nzfId);
            }

            if (winner == nzfId)
            {
                try { await _journal.DeletePendingBookingAsync(hbId, CancellationToken.None); } catch { /* best-effort */ }
                _logger.LogInformation("Book OK: hb_id={HbId} -> BP {Op} (link domkniety rownolegle dla tego samego BP)", hbId, nzfId);
                return new BookResultDto(nzfId, hbId, Linked: true, AlreadyBooked: false, null);
            }

            bool rbRace = await TryRollbackBp(nzfId, hbId);
            if (!rbRace)
                throw new BankBookingException(BookError.Orphan,
                    $"Linia zaksiegowana rownolegle; rollback naszego BP {nzfId} padl - ORPHAN (hb_id={hbId}). Usun operacje recznie w module Bankowosc.", bankOperationSubiektId: nzfId);

            if (!winner.HasValue)
                // Anomalia: @@ROWCOUNT=0, ale linia NIE jest powiazana (WHERE/status nie trafil mimo ze odczyt znalazl wiersz).
                //   Nasz BP cofniety (stan spojny) - NIE udajemy already_booked; to blad do zbadania, retry bezpieczny.
                throw new BankBookingException(BookError.Internal,
                    $"Raw UPDATE @@ROWCOUNT=0, a hb_Transakcja {hbId} nadal niepowiazana (anomalia WHERE/status) - BP cofniety, mozna ponowic.");

            _logger.LogInformation("Book: hb_id={HbId} zaksiegowana rownolegle -> operacja {Op} (already_booked)", hbId, winner);
            return new BookResultDto(winner, hbId, Linked: true, AlreadyBooked: true,
                "Transakcja zaksiegowana rownolegle (operator/inny request) - zwrocono istniejaca operacje, nasz BP cofniety.");
        }
        catch (BankBookingException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Book: NIEPRZEWIDZIANY wyjatek po utworzeniu BP {Op} (hb_id={HbId}) - sprawdzam link przed rollbackiem", nzfId, hbId);
            long? linkNow = null;
            bool linkKnown;
            try { linkNow = await Task.Run(() => ReadHbLink(hbId), CancellationToken.None); linkKnown = true; }
            catch (Exception rex) { linkKnown = false; _logger.LogError(rex, "Book: odczyt linku hb_id={HbId} padl po nieprzewidzianym wyjatku - NIE cofam BP {Op}", hbId, nzfId); }
            if (linkKnown && linkNow == nzfId)
            {
                // Link juz domkniety na NASZ BP - sukces mimo wyjatku po drodze (np. w sprzataniu).
                try { await _journal.DeletePendingBookingAsync(hbId, CancellationToken.None); } catch { /* best-effort */ }
                _logger.LogWarning("Book OK mimo wyjatku: hb_id={HbId} -> BP {Op} (link zastany)", hbId, nzfId);
                return new BookResultDto(nzfId, hbId, Linked: true, AlreadyBooked: false, null);
            }
            if (linkKnown && await TryRollbackBp(nzfId, hbId))
                throw new BankBookingException(BookError.Internal,
                    $"Nieprzewidziany blad po utworzeniu BP (hb_id={hbId}) - BP cofniety, mozna ponowic: {ex.GetType().Name}: {ex.Message}", ex);
            throw new BankBookingException(BookError.Orphan,
                $"Nieprzewidziany blad po utworzeniu BP {nzfId} (hb_id={hbId}), {(linkKnown ? "rollback padl" : "stan linku nieznany, BP NIE cofniety")} - ORPHAN. Usun/sprawdz recznie w module Bankowosc: {ex.GetType().Name}: {ex.Message}", ex, bankOperationSubiektId: nzfId);
        }
    }

    private void DeleteBankOperationCore(long nzfId)
    {
        dynamic? op = null;
        try
        {
            op = Session.FinManager.WczytajDokument(nzfId);
            op.Usun();
        }
        finally
        {
            if (op is not null) TryClose(op);
        }
    }

    // Rollback BP (nieanulowalny). Zwraca true gdy cofnieto; false (+log) gdy padl - wtedy orphan do recznego usuniecia.
    private async Task<bool> TryRollbackBp(long nzfId, long hbId)
    {
        bool ok = await TryRollbackBpCore(nzfId, hbId);
        if (ok)
        {
            try { await _journal.DeletePendingBookingAsync(hbId, CancellationToken.None); } catch { /* best-effort */ }
        }
        return ok;
    }

    private async Task<bool> TryRollbackBpCore(long nzfId, long hbId)
    {
        try
        {
            await RunOnStaAsync<bool>(() => { DeleteBankOperationCore(nzfId); return true; }, CancellationToken.None);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Book: rollback BP {Op} (hb_id={HbId}) padl - ORPHAN", nzfId, hbId);
            return false;
        }
    }

    public Task<long?> GetBookedOperationIdAsync(long hbId, CancellationToken ct) => Task.Run(() => ReadHbLink(hbId), ct);

    // ----------------------------- KSeF (wysylka e-Faktur) -----------------------------
    // POST = idempotentny "advance" maszyny stanow StatusKSeF. Pipeline (CHM, GT >= 1.80):
    //   Sprawdz (statusy 0/6/7) -> Generuj (status 1) -> Wyslij (statusy 2/8, tryb Czekaj=1)
    //   -> poll OperacjaWTle; status 4 (processing) -> PobierzNumerKSeF (numer sam nie przyjdzie!).
    // Poll KROTKIMI jobami STA co 500 ms - kolejka STA wolna dla innych requestow miedzy odczytami.
    // Release OperacjaWTle DOPIERO po Zakonczona==true (CHM nie potwierdza bezpieczenstwa release'u
    // niedokonczonej operacji) - po capie HTTP lub wyjatku przy zywym RCW wlasnosc przejmuje task
    // w tle (wyjatek: release LAST-RESORT po ~15 min, BEST-EFFORT - patrz ContinueKsefPoll...).
    // Gate _ksefInFlight: rownolegle POSTy na ten sam dokument NIE wchodza w pipeline (kolejka STA
    // serializuje pojedyncze joby, nie caly flow; nie polegamy na tym, czy Sfera ustawia status 3
    // synchronicznie przed zwroceniem OperacjaWTle).
    // Wymog srodowiskowy: Subiekt podlaczony do Konta InsERT (inaczej wyjatek -> 502).

    private sealed record KsefStart(object? Operacja, KsefStatusResponseDto? Snapshot);

    // Dokumenty z wysylka w toku (gate). Wpis trzyma takze task w tle po capie HTTP.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, byte> _ksefInFlight = new();
    // Odrzucenie przez KSeF osiagniete W TLE (po capie HTTP): dokument ma status 6, ale klient dostal 202
    // i wg kontraktu ponawia POST - a status 6 na wejsciu = "walidacja od nowa" = PONOWNA WYSYLKA (pętla,
    // klient nigdy nie widzi 422). Tło zapisuje tu Blad; najblizszy POST zwraca go JEDNORAZOWO jako Rejected.
    // Po tym kolejny POST (dane poprawione w Subiekcie) wchodzi w retry pipeline jak dotad.
    private readonly ConcurrentDictionary<long, string> _ksefBackgroundRejection = new();

    public async Task<KsefStatusResponseDto> SendInvoiceToKsefAsync(long documentSubiektId, CancellationToken ct)
    {
        // Gate per dokument: rownolegly POST dostaje snapshot jako 'sending' (kontroler -> 202).
        if (!_ksefInFlight.TryAdd(documentSubiektId, 0))
        {
            var busy = await RunOnStaAsync(() => ReadKsefStatusCore(documentSubiektId, lastBlad: null), ct)
                ?? throw new KsefException(KsefError.DocumentNotFound, $"Dokument {documentSubiektId} nie istnieje");
            // Wymus 'sending', gdy status w bazie jeszcze nie nadazyl (trzymany gate = wysylka trwa).
            return busy.KsefStatus is KsefStatusMap.Sending or KsefStatusMap.Processing
                ? busy
                : busy with { KsefStatus = KsefStatusMap.Sending };
        }

        bool handedOff = false;
        try
        {
            // Anulowanie sprawdzamy TYLKO tutaj, PRZED sekcja nieodwracalna. Dalej wszystko idzie na
            // CancellationToken.None: RunOnStaAsync nie przerywa wykonywanego delegata, a anulowany
            // Task porzucilby zwrocony RCW OperacjaWTle (wyciek + zgubiony Blad).
            ct.ThrowIfCancellationRequested();

            // Odrzucenie z poprzedniej wysylki zakonczonej W TLE: oddajemy je klientowi (422), zamiast
            // po cichu wysylac dokument ponownie. Tylko gdy dokument NADAL jest w statusie 6.
            if (_ksefBackgroundRejection.TryRemove(documentSubiektId, out var bgBlad))
            {
                KsefStatusResponseDto? current;
                try { current = await RunOnStaAsync(() => ReadKsefStatusCore(documentSubiektId, bgBlad), CancellationToken.None); }
                catch
                {
                    _ksefBackgroundRejection.TryAdd(documentSubiektId, bgBlad); // odczyt padl - odrzucenie nie moze zginac
                    throw;
                }
                if (current?.KsefStatus == KsefStatusMap.Rejected)
                {
                    throw new KsefException(KsefError.Rejected,
                        $"KSeF odrzucil dokument {documentSubiektId} (wysylka zakonczona w tle): {bgBlad}");
                }
            }

            // Krok 1 (jeden job STA): guardy + lokalne kroki pipeline (Sprawdz/Generuj sa synchroniczne
            // i szybkie - lokalny zapis w bazie) + start operacji w tle (Wyslij/PobierzNumer).
            var start = await RunOnStaAsync(() => KsefStartCore(documentSubiektId), CancellationToken.None);
            if (start.Operacja is null)
            {
                // Stan terminalny bez czekania: registered (nic do roboty) albo sending (operacja
                // operatora z GUI w toku) - kontroler mapuje na 200/202. Snapshot nie-null:
                // KsefStartCore rzuca DocumentNotFound, gdy dokument zniknal.
                return start.Snapshot!;
            }

            // Krok 2: poll do capu HTTP. Od startu operacji RCW ma ZAWSZE wlasciciela:
            // sukces -> release ponizej (po Zakonczona); cap LUB wyjatek przy zywym RCW ->
            // wlasnosc przejmuje task w tle (jednolita polityka, zero porzuconych RCW).
            bool done = false;
            string? blad = null;
            try
            {
                var deadline = DateTimeOffset.UtcNow.AddSeconds(Math.Max(5, _bridgeOptions.KsefSendTimeoutSeconds));
                while (DateTimeOffset.UtcNow < deadline)
                {
                    done = await RunOnStaAsync(() =>
                    {
                        dynamic op = start.Operacja!;
                        return (bool)op.Zakonczona;
                    }, CancellationToken.None);
                    if (done) break;
                    await Task.Delay(500, CancellationToken.None);
                }
                if (done)
                {
                    blad = await RunOnStaAsync(() => TryReadString(start.Operacja!, "Blad"), CancellationToken.None);
                }
            }
            catch (Exception ex)
            {
                // Wyjatek przy ZYWYM RCW (np. pad sesji przy odczycie Zakonczona/Blad) - nie wolno
                // go porzucic: task w tle przejmuje wlasnosc (poll + release last-resort).
                handedOff = true;
                _ = ContinueKsefPollInBackgroundAsync(documentSubiektId, start.Operacja);
                throw new KsefException(KsefError.CommunicationError,
                    $"Odczyt stanu wysylki KSeF dokumentu {documentSubiektId} nie powiodl sie: {ex.Message}", ex);
            }

            if (!done)
            {
                // Cap minal, operacja NIEdokonczona - NIE zwalniamy RCW. Wlasnosc + gate przejmuje
                // task w tle; klient dostaje 202 i ponawia POST.
                handedOff = true;
                _ = ContinueKsefPollInBackgroundAsync(documentSubiektId, start.Operacja);
                var snap = await RunOnStaAsync(() => ReadKsefStatusCore(documentSubiektId, lastBlad: null), CancellationToken.None)
                    ?? throw new KsefException(KsefError.Internal,
                        $"Dokument {documentSubiektId} zniknal w trakcie wysylki do KSeF");
                return snap.KsefStatus is KsefStatusMap.Sending or KsefStatusMap.Processing
                    ? snap
                    : snap with { KsefStatus = KsefStatusMap.Sending };
            }

            // Operacja zakonczona (Zakonczona==true): release RCW na STA. Wyjatki DALEJ (reload,
            // switch) nie dotykaja juz RCW - handoff od tego miejsca bylby double-release.
            try
            {
                await RunOnStaAsync<bool>(() =>
                {
                    // Log W DELEGACIE - inner catch polyka wyjatek, wiec outer catch by go nie zobaczyl.
                    try { Marshal.ReleaseComObject(start.Operacja!); }
                    catch (Exception rex) { _logger.LogWarning(rex, "KSeF: ReleaseComObject doc={DocId} padl (finalizer dokonczy)", documentSubiektId); }
                    return true;
                }, CancellationToken.None);
            }
            catch (Exception ex)
            {
                // Outer catch lapie TYLKO awarie poziomu kolejki (ObjectDisposed itp.) -
                // release nie moze zablokowac wyniku; RCW dokonczy finalizer GC.
                _logger.LogWarning(ex, "KSeF: job release OperacjaWTle doc={DocId} nie wykonal sie", documentSubiektId);
            }

            // Krok 3 (STA): stan koncowy z PRZELADOWANEGO dokumentu (atrybuty odswieza dopiero reload).
            var result = await RunOnStaAsync(
                    () => ReadKsefStatusCore(documentSubiektId, string.IsNullOrWhiteSpace(blad) ? null : blad),
                    CancellationToken.None)
                ?? throw new KsefException(KsefError.Internal,
                    $"Dokument {documentSubiektId} zniknal w trakcie wysylki do KSeF");

            return result.KsefStatus switch
            {
                KsefStatusMap.Rejected => throw new KsefException(KsefError.Rejected,
                    $"KSeF odrzucil dokument {documentSubiektId}: {result.Message ?? "brak opisu"}"),
                KsefStatusMap.CommunicationError => throw new KsefException(KsefError.CommunicationError,
                    $"Blad komunikacji z KSeF dla dokumentu {documentSubiektId}: {result.Message ?? "brak opisu"}"),
                // registered -> 200; sending/processing -> 202; inny stan nie-koncowy -> kontroler
                // zwraca 502 KSEF_SEND_INCOMPLETE (exhaustive mapping w KsefController).
                _ => result,
            };
        }
        finally
        {
            // Gate zwalnia ten request, CHYBA ze wlasnosc przejal task w tle (wtedy on zwolni).
            if (!handedOff) _ksefInFlight.TryRemove(documentSubiektId, out _);
        }
    }

    /// <summary>
    /// Awaituje job STA z limitem czasu OBSERWATORA. RunOnStaAsync nie umie anulowac ani przerwac
    /// delegata (COM call nie jest anulowalny) - po timeoucie job dalej siedzi w kolejce FIFO /
    /// wykonuje sie; dopinamy continuation logujaca ewentualny pozniejszy fault, zeby porzucony
    /// Task nie zgubil wyjatku (unobserved). Timeout NIE jest wiec gwarancja wykonania - przy
    /// trwale zaklinowanym STA joby nigdy nie ruszaja, ale wtedy martwy jest CALY most (health
    /// tez wisi) i leczy go restart uslugi (smierc procesu zwalnia wszystkie RCW).
    /// </summary>
    private async Task<T> AwaitStaBounded<T>(Task<T> job, TimeSpan limit, long docId, string what)
    {
        // Filtr `when`: TimeoutException rzucony PRZEZ delegata (job ukonczony faultem) ma leciec
        // do callera jako blad jobu, nie byc mylony z timeoutem obserwatora.
        try { return await job.WaitAsync(limit); }
        catch (TimeoutException) when (!job.IsCompleted)
        {
            _ = job.ContinueWith(
                t =>
                {
                    // Logger w try/catch - wyjatek z continuation bylby NOWYM unobserved fault.
                    try
                    {
                        _logger.LogWarning(t.Exception,
                            "KSeF: porzucony job STA ({What}) doc={DocId} sfaultowal po timeoucie obserwatora", what, docId);
                    }
                    catch { /* nie produkuj kolejnego faultu */ }
                },
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
            throw;
        }
    }

    /// <summary>
    /// Przejmuje wlasnosc NIEdokonczonej OperacjaWTle (cap HTTP / wyjatek przy zywym RCW):
    /// polluje do Zakonczona (interwal 2 s), potem release RCW na STA. Trzyma gate _ksefInFlight
    /// do konca (rownolegle POSTy dostaja 202). Wynik laduje w StatusKSeF dokumentu - klient
    /// odbierze go kolejnym POST-em; terminalny Blad LOGUJEMY (jedyny slad - nie ma go gdzie
    /// persystowac). POLITYKA LAST-RESORT (BEST-EFFORT): po limicie ~15 min (sprawdzanym miedzy
    /// odczytami - moze przekroczyc o jeden interwal/WaitAsync) release MIMO braku Zakonczona +
    /// log ERROR - swiadomy kompromis (wieczny brak release'u i tak skonczylby sie releasem
    /// z finalizera GC w losowym momencie, a gate nie moze byc zajety na zawsze). Przy trwale
    /// zaklinowanym STA release sie nie wykona - wtedy martwy jest caly most, restart leczy.
    /// Awaity jobow STA przez AwaitStaBounded (timeout obserwatora + continuation na fault).
    /// </summary>
    private async Task ContinueKsefPollInBackgroundAsync(long documentSubiektId, object operacja)
    {
        bool completed = false;
        try
        {
            var hardLimit = DateTimeOffset.UtcNow.AddMinutes(15);
            while (DateTimeOffset.UtcNow < hardLimit)
            {
                bool done;
                try
                {
                    done = await AwaitStaBounded(RunOnStaAsync(() =>
                    {
                        dynamic op = operacja;
                        return (bool)op.Zakonczona;
                    }, CancellationToken.None), TimeSpan.FromMinutes(2), documentSubiektId, "Zakonczona");
                }
                catch (Exception ex)
                {
                    // Stan NIEODCZYTYWALNY (pad sesji / wedged STA) - to NIE jest "zakonczona":
                    // przerywamy watch, release w finally jest last-resort (log ERROR ponizej).
                    _logger.LogWarning(ex, "KSeF: background poll doc={DocId} - odczyt stanu padl, przerywam watch", documentSubiektId);
                    break;
                }
                if (done) { completed = true; break; }
                await Task.Delay(2_000, CancellationToken.None);
            }

            if (completed)
            {
                // Terminalny Blad tylko do logu (dokument nie ma pola na ten komunikat; kolejny
                // POST na statusie 6 celowo wchodzi w retry pipeline i przyniesie swiezy Blad).
                string? blad = null;
                try
                {
                    blad = await AwaitStaBounded(
                        RunOnStaAsync(() => TryReadString(operacja, "Blad"), CancellationToken.None),
                        TimeSpan.FromMinutes(1), documentSubiektId, "Blad");
                }
                catch { /* log-only path */ }
                if (!string.IsNullOrWhiteSpace(blad))
                {
                    _logger.LogError("KSeF: background wysylka doc={DocId} zakonczona bledem: {Blad}", documentSubiektId, blad);
                }
                else
                {
                    _logger.LogInformation("KSeF: background wysylka doc={DocId} zakonczona", documentSubiektId);
                }

                // Status z PRZELADOWANEGO dokumentu: odrzucenie zapamietujemy dla najblizszego POST (patrz pole).
                // Zapis PRZED zwolnieniem gate (finally) - kolejny POST wchodzi dopiero po gate.
                try
                {
                    var final = await AwaitStaBounded(
                        RunOnStaAsync(() => ReadKsefStatusCore(documentSubiektId, blad), CancellationToken.None),
                        TimeSpan.FromMinutes(1), documentSubiektId, "StatusPoTle");
                    if (final?.KsefStatus == KsefStatusMap.Rejected)
                    {
                        _ksefBackgroundRejection[documentSubiektId] = string.IsNullOrWhiteSpace(blad) ? "brak opisu (KSeF)" : blad!;
                    }
                }
                catch (Exception sex) { _logger.LogWarning(sex, "KSeF: odczyt statusu po wysylce w tle doc={DocId} padl", documentSubiektId); }
            }
            else
            {
                _logger.LogError(
                    "KSeF: background poll doc={DocId} NIE osiagnal Zakonczona (limit 15 min / pad odczytu) - " +
                    "release last-resort; dokument moze zostac w statusie sending/processing " +
                    "(odblokowanie: operator w GUI lub ponowny POST przy statusie 4)", documentSubiektId);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "KSeF: background poll doc={DocId} przerwany", documentSubiektId);
        }
        finally
        {
            try
            {
                await AwaitStaBounded(RunOnStaAsync<bool>(() =>
                {
                    try { Marshal.ReleaseComObject(operacja); }
                    catch (Exception rex) { _logger.LogWarning(rex, "KSeF: ReleaseComObject doc={DocId} padl (finalizer dokonczy)", documentSubiektId); }
                    return true;
                }, CancellationToken.None), TimeSpan.FromMinutes(1), documentSubiektId, "Release");
            }
            catch (Exception ex)
            {
                // Symetrycznie do foreground: awaria poziomu kolejki (ObjectDisposed/wedged STA)
                // tez zostawia slad w logu; restart uslugi zwalnia RCW.
                _logger.LogWarning(ex, "KSeF: job release (tlo) doc={DocId} nie wykonal sie", documentSubiektId);
            }
            // Zdjecie gate bez POTWIERDZENIA release'u jest bezpieczne: kolejka STA jest FIFO,
            // wiec zakolejkowany release wykona sie PRZED jobami ewentualnego kolejnego POSTa.
            _ksefInFlight.TryRemove(documentSubiektId, out _);
            _logger.LogInformation("KSeF: background poll doc={DocId} zakonczony, gate zwolniony", documentSubiektId);
        }
    }

    public Task<KsefStatusResponseDto?> GetKsefStatusAsync(long documentSubiektId, CancellationToken ct)
        => RunOnStaAsync(() => ReadKsefStatusCore(documentSubiektId, lastBlad: null), ct);

    /// <summary>
    /// [STA] Guardy + advance pipeline do momentu startu operacji w tle. Zwraca (OperacjaWTle, null)
    /// gdy wystartowala wysylka/odbior numeru, albo (null, snapshot) gdy stan terminalny bez czekania.
    /// </summary>
    private KsefStart KsefStartCore(long documentSubiektId)
    {
        int status = ReadDocKsefMeta(documentSubiektId, out long docType, out long formaDokumentu);

        // SuDokument.Typ (= dok_Typ): 2=FS, 6=KFS - tylko te podlegaja e-Fakturze sprzedazy.
        if (docType != 2 && docType != 6)
        {
            throw new KsefException(KsefError.UnsupportedDocumentType,
                $"KSeF obsluguje FS (Typ=2) i KFS (Typ=6). Dokument {documentSubiektId} ma Typ={docType}.");
        }
        // FormaDokumentuEnum: 1 = gtaFormaDokumentuFakturaKSeF (most ustawia dla kontrahenta-firmy).
        if (formaDokumentu != 1)
        {
            throw new KsefException(KsefError.NotKsefInvoice,
                $"Dokument {documentSubiektId} ma FormaDokumentu={formaDokumentu} (nie-KSeF) - nie podlega wysylce do KSeF.");
        }

        // 5 registered: nic do roboty. 3 sending: operacja (nasza albo operatora z GUI) w toku.
        if (status is 5 or 3)
        {
            // Null-guard: dokument mogl zniknac miedzy odczytem meta a snapshotem (anulacja w GUI).
            var snapshot = ReadKsefStatusCore(documentSubiektId, lastBlad: null)
                ?? throw new KsefException(KsefError.DocumentNotFound,
                    $"Dokument {documentSubiektId} zniknal miedzy odczytem statusu a snapshotem");
            return new KsefStart(null, snapshot);
        }

        dynamic manager = Session.EFakturyKSeFManager;

        // 4 processing: dokument wyslany, numer KSeF trzeba DOCIAGNAC (sam nie przyjdzie).
        if (status == 4)
        {
            object? operacjaOdbioru;
            try { operacjaOdbioru = (object?)manager.PobierzNumerKSeF((int)documentSubiektId); }
            catch (Exception ex)
            {
                throw new KsefException(KsefError.CommunicationError,
                    $"PobierzNumerKSeF dla dokumentu {documentSubiektId} nie powiodlo sie: {ex.Message}", ex);
            }
            // Guard: COM moze zwrocic Nothing - bez uchwytu operacji nie ma czego pollowac,
            // a KsefStart(null, null) skonczylby sie NRE w kontrolerze zamiast czytelnego bledu.
            return new KsefStart(operacjaOdbioru ?? throw new KsefException(KsefError.Internal,
                $"PobierzNumerKSeF dla dokumentu {documentSubiektId} zwrocil null (COM Nothing) - brak uchwytu operacji"), null);
        }

        // 0 none / 6 rejected / 7 validation_failed: walidacja od nowa (dane mogly zostac poprawione;
        // odrzucenie NA WEJSCIU nie jest bledem - bledem jest odrzucenie WYNIKIEM biezacej wysylki).
        if (status is 0 or 6 or 7)
        {
            try { manager.SprawdzPoprawnoscEFakturyKSeF((int)documentSubiektId); }
            catch (Exception ex)
            {
                throw new KsefException(KsefError.ValidationFailed,
                    $"Walidacja e-Faktury dokumentu {documentSubiektId} nie powiodla sie: {ex.Message}", ex);
            }
            status = ReadDocKsefMeta(documentSubiektId, out _, out _);
            if (status == 7)
            {
                throw new KsefException(KsefError.ValidationFailed,
                    $"Dokument {documentSubiektId} nie spelnia wymagan schemy e-Faktury (StatusKSeF=7).");
            }
        }

        // 1 validated: generacja e-Faktury (lokalny zapis w bazie, bez wysylki).
        if (status == 1)
        {
            try { manager.GenerujEFaktureKSeF((int)documentSubiektId); }
            catch (Exception ex)
            {
                throw new KsefException(KsefError.ValidationFailed,
                    $"Generowanie e-Faktury dokumentu {documentSubiektId} nie powiodlo sie: {ex.Message}", ex);
            }
            status = ReadDocKsefMeta(documentSubiektId, out _, out _);
        }

        // Oczekiwane: 2 generated (swieza generacja) lub 8 communication_error (retry - e-Faktura JUZ
        // wygenerowana, Generuj dla 8 niedozwolone wg CHM, Wyslij wymaga tylko wygenerowanej e-Faktury).
        if (status is not (2 or 8))
        {
            throw new KsefException(KsefError.Internal,
                $"Nieoczekiwany StatusKSeF={status} dokumentu {documentSubiektId} po generacji e-Faktury.");
        }

        // gtaTrybOczekiwaniaNaNrKSeFCzekaj = 1: operacja w tle czeka na nadanie numeru KSeF.
        object? operacjaWysylki;
        try { operacjaWysylki = (object?)manager.WyslijEFaktureKSeF((int)documentSubiektId, 1); }
        catch (Exception ex)
        {
            throw new KsefException(KsefError.CommunicationError,
                $"Start wysylki dokumentu {documentSubiektId} do KSeF nie powiodl sie (Konto InsERT podlaczone? KSeF skonfigurowany?): {ex.Message}", ex);
        }
        // Guard: COM moze zwrocic Nothing - patrz galaz statusu 4.
        return new KsefStart(operacjaWysylki ?? throw new KsefException(KsefError.Internal,
            $"WyslijEFaktureKSeF dla dokumentu {documentSubiektId} zwrocil null (COM Nothing) - brak uchwytu operacji"), null);
    }

    /// <summary>
    /// [STA] Wczytuje dokument, czyta {StatusKSeF, Typ, FormaDokumentu} i NATYCHMIAST zwalnia COM
    /// (metody KSeF biora dokId - trzymanie otwartego SuDokument grozi lockiem edycji).
    /// Rzuca KsefException(DocumentNotFound) gdy dokument nie istnieje (duchy tez).
    /// </summary>
    private int ReadDocKsefMeta(long documentSubiektId, out long docType, out long formaDokumentu)
    {
        dynamic? dok = null;
        try
        {
            try { dok = Session.SuDokumentyManager.WczytajDokument(documentSubiektId); }
            catch (Exception ex)
            {
                if (!IsSessionAlive())
                {
                    throw new KsefException(KsefError.CommunicationError, $"Sesja Sfery niedostepna przy odczycie dokumentu {documentSubiektId} - ponow pozniej.", ex);
                }
                throw new KsefException(KsefError.DocumentNotFound, $"Dokument {documentSubiektId} nie istnieje", ex);
            }
            if (dok is null)
            {
                throw new KsefException(KsefError.DocumentNotFound, $"Dokument {documentSubiektId} nie istnieje");
            }
            docType = TryReadInt64((object)dok, "Typ") ?? -1;
            formaDokumentu = TryReadInt64((object)dok, "FormaDokumentu") ?? -1;
            // StatusKSeF przychodzi jako enum COM - dynamic rzutuje na int przez TryReadInt64.
            return (int)(TryReadInt64((object)dok, "StatusKSeF") ?? 0);
        }
        finally
        {
            // TryClose (Zamknij + release) - idiom repo dla SuDokument (por. GetSettlementsCore);
            // helper obsluguje null.
            TryClose(dok);
        }
    }

    /// <summary>[STA] Snapshot stanu KSeF z przeladowanego dokumentu. Null = dokument nie istnieje.</summary>
    private KsefStatusResponseDto? ReadKsefStatusCore(long documentSubiektId, string? lastBlad)
    {
        dynamic? dok = null;
        try
        {
            try { dok = Session.SuDokumentyManager.WczytajDokument(documentSubiektId); }
            catch (Exception ex)
            {
                if (!IsSessionAlive())
                {
                    throw new KsefException(KsefError.CommunicationError, $"Sesja Sfery niedostepna przy odczycie dokumentu {documentSubiektId} - ponow pozniej.", ex);
                }
                return null;
            }
            if (dok is null) return null;

            int status = (int)(TryReadInt64((object)dok, "StatusKSeF") ?? 0);
            string? numer = TryReadString((object)dok, "NumerKSeF");
            string? dataNumeru = TryReadDateString((object)dok, "DataNumeruKSeF");

            return new KsefStatusResponseDto(
                DocumentId: $"sub_{documentSubiektId}",
                KsefStatus: KsefStatusMap.ToApiString(status),
                KsefNumber: string.IsNullOrWhiteSpace(numer) ? null : numer,
                KsefNumberDate: dataNumeru,
                Message: lastBlad);
        }
        finally
        {
            // TryClose (Zamknij + release) - idiom repo dla SuDokument (por. GetSettlementsCore);
            // helper obsluguje null.
            TryClose(dok);
        }
    }

    private long CreateBankOperationCore(HbTxForBooking tx, long? contractorId)
    {
        // C (uznanie/wplata) -> BP (gtaDokFinTypBP=19); D (obciazenie/wyplata) -> BW (20). Kwota = magnitude, double.
        int typ = tx.Oznaczenie.Equals("C", StringComparison.OrdinalIgnoreCase) ? 19 : 20;
        dynamic? bp = null;
        try
        {
            // Fazy Build / Save / ReadId przez BankOperationSave (klasyfikacja: BookFailureClassifier, spec W1):
            // wyjatek Z lub PO Zapisz daje Internal (HB_BOOKING_FAILED = klient ponawia = DRUGI BP) TYLKO dla
            // HRESULT-ow "odrzucone przez zywy proces"; reszta = Orphan bez id. Wyjatki nie-COM (binder, konwersja)
            // tez ida przez klasyfikator - wczesniej wychodzily z RunOnStaAsync do catch-all jako INTERNAL_ERROR.
            return BankOperationSave.Run(
                build: () =>
                {
                    bp = Session.FinManager.DodajOperacjeBankowa(typ, tx.RachunekId!.Value);
                    BuildBankOperation((object)bp, tx, contractorId);
                },
                save: () => bp!.Zapisz(),
                readId: () => ToInt64(bp!.Identyfikator));
        }
        catch (BankBookingException ex)
        {
            _logger.LogError(ex, "Book CreateBP: {Reason} (rb_Id={Rb}): {Msg}", ex.Reason, tx.RachunekId, ex.Message);
            throw;
        }
        finally
        {
            if (bp is not null) TryClose(bp);
        }
    }

    /// <summary>[STA] Faza Build: atrybuty BP/BW PRZED Zapisz (kolejnosc jak w przykladzie CHM DodajOperacjeBankowa).
    /// Parametr jako object (nie dynamic) - wywolanie prywatnej metody z argumentem dynamic szloby przez runtime binder.</summary>
    private void BuildBankOperation(object bpObj, HbTxForBooking tx, long? contractorId)
    {
        dynamic bp = bpObj;

        // SetCom (reflection InvokeMember) opakowuje bledy COM w TargetInvocationException - rozpakowujemy,
        // logujemy property + HRESULT i rzucamy czytelny blad (zamiast golego TargetInvocationException).
        void SetLogged(string prop, object val)
        {
            try { SetCom(bpObj, prop, val); }
            catch (Exception ex)
            {
                var com = ex is System.Reflection.TargetInvocationException tie && tie.InnerException is not null ? tie.InnerException : ex;
                int hr = com is COMException ce ? ce.ErrorCode : Marshal.GetHRForException(com);
                _logger.LogError(com, "Book CreateBP: SetCom({Prop}={Val}) padl 0x{Hr:X8}", prop, val, hr);
                throw new BankBookingException(BookError.Internal, $"Ustawienie {prop}={val} na operacji bankowej padlo: 0x{hr:X8} {com.Message}", ex);
            }
        }

        // Kolejnosc jak w przykladzie CHM DodajOperacjeBankowa: kontrahent/brak-danych-kh PRZED kwota.
        if (contractorId.HasValue)
        {
            try { bp.ObiektPowiazanyWstaw(1, contractorId.Value); } // 1 = gtaDokFinObiektKontrahent
            catch (Exception ex)
            {
                var com = ex is System.Reflection.TargetInvocationException tie && tie.InnerException is not null ? tie.InnerException : ex;
                int hr = com is COMException ce ? ce.ErrorCode : Marshal.GetHRForException(com);
                _logger.LogError(com, "Book CreateBP: ObiektPowiazanyWstaw(kontrahent={Kh}) padl 0x{Hr:X8}", contractorId.Value, hr);
                throw new BankBookingException(BookError.Internal, $"Powiazanie kontrahenta {contractorId.Value} z operacja bankowa padlo: 0x{hr:X8} {com.Message}", ex);
            }
        }
        else
        {
            TrySet(bpObj, "OperacjaBezDanychKh", true);
        }

        // KWOTA przez WartoscPoczatkowaWaluta (settable). WartoscPoczatkowa jest READ-ONLY ("Aby ustawic wartosc
        // poczatkowa ... uzyj WartoscPoczatkowaWaluta" - CHM) i jej set rzucal. Dla PLN waluta dokumentu = bazowa.
        SetLogged("WartoscPoczatkowaWaluta", (double)Math.Abs(tx.Kwota!.Value));
        // hb_DataKsiegowania bywa NULL -> fallback na hb_DataWaluty; bez obu Sfera da date dzisiejsza (glosno w logu).
        var dataOperacji = tx.Data ?? tx.DataWaluty;
        if (dataOperacji.HasValue) SetLogged("Data", dataOperacji.Value);
        else _logger.LogWarning("Book CreateBP: hb_DataKsiegowania i hb_DataWaluty NULL - operacja dostanie date dzisiejsza");

        // TYTUL: chcemy SUROWY opis przelewu (hb_Tytul) jak operacja reczna w GUI. DodajOperacjeBankowa domyslnie
        // ustawia GenerujTytulemNaPodstawieRozl=true (mimo nzf_GenerujTytulem DEFAULT 0 w schemacie) - wtedy Subiekt
        // po rozliczeniu REGENERUJE "Tytulem" z numerow rozrachunkow ("FS 101/05(1230.00)"), nadpisujac nasz surowy
        // tytul (stad wczesniej Tytulem "nie dzialal"). GUI ma ten checkbox ODZNACZONY. Wylaczamy autogeneracje
        // (atrybut FinDokument od GT 1.32 -> nzf_GenerujTytulem) PRZED ustawieniem Tytulem. Bezwarunkowo, by byc 1:1
        // z reczna operacja (idempotentne; przy OperacjaBezDanychKh=true Sfera i tak sama daje false - CHM).
        TrySet(bpObj, "GenerujTytulemNaPodstawieRozl", false);
        // nzf_Tytulem to TTytulem = varchar(144). hb_Tytul bywa dluzszy (np. hb_id=13128: 180 znakow) -> set
        // rzucalby "wartosc za dluga", a TrySet polykal wyjatek -> pole zostawalo NULL. Przycinamy do 144 jak GUI.
        // Glosny, ale NIE-fatalny set (Warning, nie throw): tytul to pole opisowe - nie wywala ksiegowania,
        // ale ewentualny blad NIE ginie po cichu (lekcja z TrySet).
        if (!string.IsNullOrEmpty(tx.Tytul))
        {
            var tytul = tx.Tytul.Length > 144 ? tx.Tytul[..144] : tx.Tytul;
            try { SetCom(bpObj, "Tytulem", tytul); }
            catch (Exception ex)
            {
                var com = ex is System.Reflection.TargetInvocationException tie && tie.InnerException is not null ? tie.InnerException : ex;
                _logger.LogWarning(com, "Book CreateBP: ustawienie Tytulem (len={Len}) padlo - operacja bez tytulu", tytul.Length);
            }
        }

        // UZGODNIENIE operacji z wyciagiem (przez Sfere, w tym samym Zapisz - nie raw UPDATE nz__Finanse!).
        // FinDokument ma 3 settable atrybuty (CHM, od GT 1.13): NrWyciagu->nzf_NumerWyciagu,
        // UzgodnienieData->nzf_DataUzgodnienia, UzgodnienieTyp->nzf_Status (enum: 2=gtaOperBankZgodna).
        // Bez tego operacja jest "luzna ?" w gridzie (nzf_Status=1 do uzgodnienia) - rozjazd vs reczne GUI.
        // LAGODNA DEGRADACJA: uzgodnienie to UX/operacyjny gap, NIE integralnosc - blad set NIE wywala
        // ksiegowania (operacja i tak powstanie + zlinkuje sie), tylko log ostrzezenia (NIE po cichu).
        // Uzgadniamy TYLKO gdy mamy numer wyciagu z pliku banku (hb_NumerWyciagu) - bez numeru nie ma sie
        // z czym uzgadniac, wiec zostawiamy "do uzgodnienia" (uczciwie) zamiast falszywie oznaczac "zgodna".
        string? numerWyciagu = tx.NumerWyciagu?.Trim();
        if (!string.IsNullOrEmpty(numerWyciagu))
        {
            bool TryReconcile(string prop, object val)
            {
                try { SetCom(bpObj, prop, val); return true; }
                catch (Exception ex)
                {
                    var com = ex is System.Reflection.TargetInvocationException tie && tie.InnerException is not null ? tie.InnerException : ex;
                    _logger.LogWarning(com, "Book CreateBP: uzgodnienie {Prop}={Val} padlo hb_NumerWyciagu={Nr}", prop, val, numerWyciagu);
                    return false;
                }
            }
            // ALL-OR-NOTHING: oznaczamy "zgodna" (UzgodnienieTyp=2) TYLKO gdy OBA pola danych weszly. Inaczej
            // powstalby nzf_Status=2 z niekompletnym uzgodnieniem (np. pusty numer/data) = falszywa zgodnosc.
            // '&' (nie '&&') - oba zawsze probowane, oba ewentualne bledy zalogowane.
            if (TryReconcile("NrWyciagu", numerWyciagu) & TryReconcile("UzgodnienieData", DateTime.Today))
                TryReconcile("UzgodnienieTyp", 2);           // nzf_Status=2 gtaOperBankZgodna (znika "?" z gridu)
            else
                _logger.LogWarning("Book CreateBP: uzgodnienie niekompletne - operacja zostaje NIEuzgodniona (nzf_Status=1)");
        }
        else
        {
            _logger.LogInformation("Book CreateBP: brak hb_NumerWyciagu - operacja zostaje NIEuzgodniona (nzf_Status=1)");
        }
    }

    private HbTxForBooking? ReadHbTransactionForBooking(long hbId)
    {
        using var conn = new Microsoft.Data.SqlClient.SqlConnection(SqlConnStr());
        conn.Open();
        using var cmd = conn.CreateCommand();
        // hb_IdNaglowekTr + hb_Status do raw UPDATE (zlozony WHERE jak w profilerze + guard statusu);
        // rb_IdWaluty (char(3), default 'PLN') do guardu waluty (R7); hb_NumerWyciagu (numer wyciagu z PLIKU
        // banku, varchar(30) "unikalny w obrebie roku") do uzgodnienia operacji - NIE generujemy, bierzemy z pliku.
        cmd.CommandText = "SELECT t.hb_Kwota, t.hb_DataKsiegowania, t.hb_DataWaluty, t.hb_Oznaczenie, t.hb_Tytul, t.hb_idOperacjiBankowej, "
                        + "t.hb_IdNaglowekTr, t.hb_Status, n.hb_IdRachunku, n.hb_NumerWyciagu, rb.rb_IdWaluty "
                        + "FROM hb_Transakcja t "
                        + "LEFT JOIN hb_NaglowekIStopka n ON n.hb_IdNaglowek = t.hb_IdNaglowekTr "
                        + "LEFT JOIN rb__RachBankowy rb ON rb.rb_Id = n.hb_IdRachunku "
                        + "WHERE t.hb_IdTransakcji = @hb";
        cmd.CommandTimeout = 30;
        cmd.Parameters.AddWithValue("@hb", hbId);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        return new HbTxForBooking(
            Kwota: r["hb_Kwota"] is DBNull ? null : Convert.ToDecimal(r["hb_Kwota"]),   // money NULL w schemacie -> 422, nie crash
            Data: r["hb_DataKsiegowania"] is DateTime d ? d : null,
            DataWaluty: r["hb_DataWaluty"] is DateTime dw ? dw : null,
            Oznaczenie: r["hb_Oznaczenie"]?.ToString() ?? "C",
            Tytul: r["hb_Tytul"] as string,
            ExistingOpId: r["hb_idOperacjiBankowej"] != DBNull.Value ? Convert.ToInt64(r["hb_idOperacjiBankowej"]) : null,
            RachunekId: r["hb_IdRachunku"] != DBNull.Value ? Convert.ToInt64(r["hb_IdRachunku"]) : null,
            NaglowekId: Convert.ToInt64(r["hb_IdNaglowekTr"]),
            Status: Convert.ToInt32(r["hb_Status"]),
            Currency: r["rb_IdWaluty"] == DBNull.Value ? null : r["rb_IdWaluty"].ToString(),
            NumerWyciagu: r["hb_NumerWyciagu"] == DBNull.Value ? null : r["hb_NumerWyciagu"].ToString());
    }

    private long? ReadHbLink(long hbId)
    {
        using var conn = new Microsoft.Data.SqlClient.SqlConnection(SqlConnStr());
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT hb_idOperacjiBankowej FROM hb_Transakcja WHERE hb_IdTransakcji = @hb";
        cmd.CommandTimeout = 30;
        cmd.Parameters.AddWithValue("@hb", hbId);
        var v = cmd.ExecuteScalar();
        return v is null || v == DBNull.Value ? null : Convert.ToInt64(v);
    }

    // Wariant B: most domyka link transakcji wyciagu -> operacja bankowa raw UPDATE-em (Sfera nie wystawia API hb_).
    // Odwzorowuje DOKLADNIE UPDATE z profilera GUI "Zaksieguj" (hb_Status=1 LITERAL), PLUS atomowy guard
    // "AND hb_idOperacjiBankowej IS NULL": @@ROWCOUNT==1 = ustawilismy link; ==0 = linia juz powiazana (operator GUI
    // lub rownolegly request) - NIE nadpisujemy cudzego linku. Audyt schematu (2026-06-14) potwierdzil: hb_Transakcja
    // ma 0 triggerow, 0 FK/CHECK na hb_idOperacjiBankowej/hb_Status, zaden artefakt SQL nie pisze tych kolumn -
    // ten UPDATE niczego nie kaskaduje. NIE ruszamy hb_PowiazanieTransakcji ani ins_blokada (cross-process race
    // chroni atomowy guard IS NULL: przegrany cofa swoj BP). hb_IdTransakcji to PK, ale zlozony WHERE = jak GUI.
    private int LinkHbToOperation(long hbId, long naglowekId, long nzfId)
    {
        using var conn = new Microsoft.Data.SqlClient.SqlConnection(SqlConnStr());
        conn.Open();
        using var cmd = conn.CreateCommand();
        // Guard w SAMYM UPDATE (nie tylko pre-check): IS NULL (brak linku) + hb_Status IN(0,4) (linia wciaz "do
        // zaksiegowania"). Eliminuje wyscig "status zmienil sie po odczycie a link nadal NULL". @@ROWCOUNT==0 gdy
        // ktorykolwiek warunek nie zachodzi -> wolajacy cofa swoj BP i czyta zwyciezce.
        cmd.CommandText =
            "UPDATE hb_Transakcja SET hb_idOperacjiBankowej = @nzf, hb_Status = 1 "
          + "WHERE hb_IdNaglowekTr = @nag AND hb_IdTransakcji = @hb AND hb_idOperacjiBankowej IS NULL AND hb_Status IN (0,4); "
          + "SELECT @@ROWCOUNT;";
        cmd.CommandTimeout = 30;
        cmd.Parameters.AddWithValue("@nzf", nzfId);
        cmd.Parameters.AddWithValue("@nag", naglowekId);
        cmd.Parameters.AddWithValue("@hb", hbId);
        var rows = cmd.ExecuteScalar();
        return rows is null || rows == DBNull.Value ? 0 : Convert.ToInt32(rows);
    }


    private InvoiceResponseDto CreateReceiptCore(ReceiptIssueRequestDto request)
    {
        // PZ - Przyjęcie Zewnętrzne. Dokument magazynowy (zwiększa stan).
        // Dostawca (request.Supplier) jest kontrahentem.
        // Magazyn ustawiamy PER POZYCJA (SuPozycja.MagazynId), NIE na dokumencie -
        // MagazynOdbiorczyId/NadawczyId są atrybutami dla MM (przesunięć miedzymagazynowych)
        // wg pomocy Sfery. Dla PZ ustawienie pz.MagazynOdbiorczyId rzuca NotImplemented
        // z ComObject (sprawdzone empirycznie v0.7.29). Subiekt sam wpisze dok_MagId
        // z magazynu pierwszej pozycji.
        // Anti-duplicate po external_reference w Uwagach (jak FS/MM) - retry z innym
        // Idempotency-Key nie może dublować PZ (zawyżony stan magazynowy + podwójny
        // koszt zakupu). Dodane w audycie 2026-06-10 - wcześniej PZ nie miał tej warstwy.
        // Fail-closed (v0.20.0): awaria skanu rzuca DuplicateCheckUnavailableException (503) - PZ NIE powstaje.
        var existingPz = FindExistingDocumentByReference(request.ExternalReference, DokTyp.PZ);
        if (existingPz is not null)
        {
            throw new DuplicateInvoiceException(existingPz.Id, existingPz.Number, request.ExternalReference);
        }

        // Magazyn dokumentu = magazyn roboczy sesji (Subiekt.MagazynId), ustawiany per request
        // (jak FS). Per-pozycja SuPozycja.MagazynId nie wystarcza na tym Subiekcie.
        int? prevWarehouse = SetSessionWarehouse(request.WarehouseSubiektId);
        dynamic? pz = null;
        try
        {
            pz = Session.SuDokumentyManager.DodajPZ();
            // PZ liczy od cen netto (default Sfery). NIE ustawiamy LiczonyOdCenBrutto=true -
            // dla PZ rzuca 0x80004005 (E_FAIL) na Zapisz(). Sprawdzone empirycznie + spojne
            // z istniejacymi PZ klienta (ob_CenaNetto wpisane wprost, ob_CenaBrutto wyliczone).

            // Find-or-create kontrahenta (dostawcy).
            long contractorId = ResolveOrCreateContractor(request.Supplier);

            // KLUCZOWE dla dokumentow MAGAZYNOWYCH (PZ, WZ, MM): uzywamy OdbiorcaId, NIE
            // KontrahentId. Pomoc Sfery wprost: "Dla dokumentow magazynowych pole to zawiera
            // identyfikator kontrahenta, dla ktorego ma byc dokument magazynowy wystawiony.
            // Z tego wzgledu dla dokumentow magazynowych nalezy poslugiwac sie atrybutem
            // OdbiorcaId a nie KontrahentId." (SuDokument_OdbiorcaId.htm). Setowanie
            // KontrahentId na PZ powodowalo 0x80004005 na Zapisz().
            pz.OdbiorcaId = contractorId;

            // NumerOryginalny - login kupujacego z Allegro (dla dropshippingu identyfikuje
            // dla kogo PZ wystawione). Sfera limituje do 30 znakow + nie dopuszcza NULL.
            if (!string.IsNullOrEmpty(request.OriginalNumber))
            {
                string numerOryg = request.OriginalNumber.Length > 30
                    ? request.OriginalNumber.Substring(0, 30)
                    : request.OriginalNumber;
                TrySet(pz, "NumerOryginalny", numerOryg);
            }

            // Link PZ->FS (DoDokumentuId) usunięty jako dead code (audyt 2026-06-10 pkt 7):
            // FS wymaga stanu magazynowego, więc PZ ZAWSZE idzie przed FS i source_invoice_
            // subiekt_id było zawsze null. Pole w JSON jest nadal tolerowane (ignorowane).

            int? perLineWarehouseId = request.WarehouseSubiektId;
            foreach (var line in request.Lines)
            {
                AddLineToDocument(pz, line.Ean, line.NameFallback, line.Quantity, line.Unit, line.UnitPriceGross, perLineWarehouseId, useNetPrice: true, vatRate: line.VatRate, unitPriceNet: line.UnitPriceNet);
            }

            pz.Uwagi = BuildUwagiWithReference(request.Notes, request.ExternalReference);

            // issue_date PZ - wcześniej cicho ignorowane (audyt pkt 4). PZ to dokument
            // magazynowy: ustawiamy parę DataMagazynowa + DataWystawienia (pomoc Sfery
            // wymaga modyfikacji obu dla dokumentów magazynowych, przykład przy MM).
            // Set tylko gdy data inna niż dzisiejsza, twardo - zła data = zły okres
            // VAT/stanów, lepiej głośno odmówić.
            SetDocumentDateIfBackdated(pz, "DataMagazynowa", request.IssueDate);
            SetDocumentDateIfBackdated(pz, "DataWystawienia", request.IssueDate);

            // Diagnostyka: log stanu PZ tuz przed Zapisz(). 0x80004005 z Sfery to ogolny
            // E_FAIL bez szczegolow (excepInfo gubione przez RuntimeBinder), wiec logujemy
            // co wgralismy zeby porownac z istniejacymi PZ klienta.
            try
            {
                int liczbaPozycji = 0;
                try { liczbaPozycji = (int)pz.Pozycje.Liczba; } catch { /* best effort */ }
                _logger.LogInformation(
                    "PZ przed Zapisz: KontrahentId={KontrahentId}, Pozycji={Liczba}, Uwagi.len={UwagiLen}, MagPerLine={Mag}, NetMode=true",
                    contractorId,
                    liczbaPozycji,
                    (request.Notes ?? "").Length,
                    perLineWarehouseId);
            }
            catch { /* logging best-effort */ }

            try
            {
                pz.Zapisz();
            }
            catch (Exception ex)
            {
                // Sfera zwraca opisy bledow przez IErrorInfo - dynamic binder czesto je traci.
                // Marshal.GetExceptionForHR z aktualnym error info pozwala odzyskac tekst.
                string detail = ex.Message;
                if (ex is COMException com)
                {
                    var resolved = Marshal.GetExceptionForHR(com.ErrorCode);
                    if (resolved != null && !string.IsNullOrEmpty(resolved.Message)
                        && resolved.Message != ex.Message)
                    {
                        detail = $"{ex.Message} | IErrorInfo: {resolved.Message}";
                    }
                    _logger.LogError(ex, "PZ.Zapisz() COM HRESULT=0x{HR:X8}: {Detail}", com.ErrorCode, detail);
                }
                else
                {
                    _logger.LogError(ex, "PZ.Zapisz() failed: {Detail}", detail);
                }
                throw;
            }

            long subiektId = ToInt64(pz.Identyfikator);
            string number = (string)pz.NumerPelny;
            DateTimeOffset issuedAt = DateTimeOffset.UtcNow;
            _lastInvoiceAt = issuedAt;

            string? pdfBase64 = TryGeneratePdf(pz, subiektId);

            // Kwoty z zapisanego PZ tą samą ścieżką co GET /receipts/{id} (ReadTotals) - fail-soft: nieczytelny atrybut = null,
            // odczyt po Zapisz nie rzuca (zapisany PZ + 500 = ponowienie). Brutto z linii tylko gdy dokument go nie podał.
            var totals = DocumentTotals.ForIssuedReceipt(ReadTotals((object)pz), request.Lines);

            return new InvoiceResponseDto(
                Id: $"sub_{subiektId}",
                SubiektId: subiektId,
                Number: number,
                IssuedAt: issuedAt,
                ContractorSubiektId: contractorId,
                Totals: totals,
                PdfUrl: null,
                PdfBase64: pdfBase64);
        }
        finally
        {
            TryClose(pz);
            RestoreSessionWarehouse(prevWarehouse);
        }
    }

    private TransferResponseDto CreateTransferCore(TransferRequestDto request)
    {
        // MM - przesunięcie międzymagazynowe. Dokument WEWNĘTRZNY (nie idzie do KSeF).
        // Magazyny ustawiamy NA DOKUMENCIE: MagazynNadawczyId (źródło) + MagazynOdbiorczyId
        // (cel) - to dedykowane atrybuty MM (dla FS/PZ rzucają NotImplemented; pomoc Sfery
        // SuDokument_MagazynNadawczyId/OdbiorczyId). Pozycje tylko towarowe (po EAN), bez ceny -
        // wartość MM Subiekt liczy z kosztu towaru.

        // Anti-duplicate po external_reference w Uwagach (jak FS) - ochrona przed podwójnym MM przy retry/timeout.
        // Fail-closed (v0.20.0): awaria skanu rzuca DuplicateCheckUnavailableException (503) - MM NIE powstaje.
        var existingMm = FindExistingDocumentByReference(request.ExternalReference, DokTyp.MM);
        if (existingMm is not null)
        {
            throw new DuplicateInvoiceException(existingMm.Id, existingMm.Number, request.ExternalReference);
        }

        dynamic? mm = null;
        try
        {
            mm = Session.SuDokumentyManager.DodajMM();
            mm.MagazynNadawczyId = request.SourceWarehouseId;
            mm.MagazynOdbiorczyId = request.DestWarehouseId;

            foreach (var line in request.Lines)
            {
                if (string.IsNullOrWhiteSpace(line.Ean))
                {
                    throw new InvalidOperationException(
                        "MM: każda pozycja musi mieć EAN (przesuwamy realny towar magazynowy, nie usługę).");
                }
                if (!(bool)Session.Towary.Istnieje(line.Ean))
                {
                    throw new MissingProductException(line.Ean);
                }

                dynamic towar = Session.Towary.Wczytaj(line.Ean);
                try
                {
                    dynamic pos = mm.Pozycje.Dodaj(towar);
                    pos.IloscJm = ToComQuantity(line.Quantity);
                    pos.Jm = string.IsNullOrEmpty(line.Unit) ? "szt." : line.Unit;
                }
                finally
                {
                    TryClose(towar);
                }
            }

            mm.Uwagi = BuildUwagiWithReference(request.Notes, request.ExternalReference);

            mm.Zapisz();

            long subiektId = ToInt64(mm.Identyfikator);
            string number = (string)mm.NumerPelny;
            _lastInvoiceAt = DateTimeOffset.UtcNow;

            return new TransferResponseDto(
                Id: $"sub_{subiektId}",
                SubiektId: subiektId,
                Number: number,
                IssuedAt: _lastInvoiceAt.Value,
                SourceWarehouseId: request.SourceWarehouseId,
                DestWarehouseId: request.DestWarehouseId);
        }
        finally
        {
            TryClose(mm);
        }
    }

    // -------------------------- Settlements (rozliczenia rozrachunkow) --------------------------

    private SettlementResponseDto CreateSettlementCore(long documentSubiektId, SettlementCreateRequestDto req)
    {
        if (req.Amount <= 0m)
        {
            throw new SettlementException(SettlementError.InvalidAmount, "amount musi byc > 0");
        }
        // Normalizacja precyzji - WartoscBiezaca ma 2 miejsca; bez tego groszowy rozjazd przy walidacji/Rozlicz.
        decimal amount = Math.Round(req.Amount, 2, MidpointRounding.AwayFromZero);

        dynamic? dok = null;
        dynamic? rozrachunek = null;
        dynamic? bankOp = null;
        try
        {
            // 1. Dokument: istnienie + typ. SuDokument.Typ (= dok_Typ): lista i kierunki w SettlementRules; KFZ i inne -> odrzuc.
            try { dok = Session.SuDokumentyManager.WczytajDokument(documentSubiektId); }
            catch (Exception ex)
            {
                if (!IsSessionAlive()) throw new SettlementException(SettlementError.ScanFailed, $"Sesja Sfery niedostepna przy odczycie dokumentu {documentSubiektId} - ponow pozniej.", ex);
                throw new SettlementException(SettlementError.DocumentNotFound, $"Dokument {documentSubiektId} nie istnieje", ex);
            }
            if (dok is null) throw new SettlementException(SettlementError.DocumentNotFound, $"Dokument {documentSubiektId} nie istnieje");
            long docType = TryReadInt64((object)dok, "Typ") ?? -1;
            if (!SettlementRules.IsSupportedDocument(docType))
            {
                throw new SettlementException(SettlementError.UnsupportedDocumentType,
                    $"Rozliczenia obsluguja tylko FZ (Typ=1), FS (Typ=2), RS (Typ=4) i KFS (Typ=6). Dokument {documentSubiektId} ma Typ={docType} - nieobslugiwany.");
            }

            // 2. Wczytaj ISTNIEJACA operacje bankowa (zaimportowany przelew) po nzf_Id - potrzebny kontrahent + saldo.
            bool bankExists;
            try { bankExists = (bool)Session.FinManager.Istnieje(req.BankOperationSubiektId); }
            catch (Exception ex)
            {
                if (!IsSessionAlive()) throw new SettlementException(SettlementError.ScanFailed, $"Sesja Sfery niedostepna przy odczycie operacji bankowej {req.BankOperationSubiektId} - ponow pozniej.", ex);
                bankExists = false;
            }
            if (!bankExists) throw new SettlementException(SettlementError.BankOperationNotFound, $"Operacja bankowa {req.BankOperationSubiektId} nie istnieje w nz__Finanse");
            try { bankOp = Session.FinManager.WczytajDokument(req.BankOperationSubiektId); }
            catch (Exception ex) { throw new SettlementException(SettlementError.BankOperationNotFound, $"Nie mozna wczytac operacji bankowej {req.BankOperationSubiektId}", ex); }

            // Guard typu: bank_operation_subiekt_id to nzf_Id - bez tego KP/KW, splata albo INNY rozrachunek tego
            // samego kontrahenta przechodzil wszystkie guardy i Rozlicz je spinal. Typ po kolumnie DB nzf_Typ
            // (19=BP, 20=BW) w filtrze OtworzKolekcje - jak /bank-operations (COM Typ != DB od GT 1.17).
            // Kierunek wynika z dokumentu: FS/RS tylko z wplata BP, FZ/KFS tylko z wyplata BW.
            int bankOperationType = SettlementRules.BankOperationTypeFor(docType);
            if (!HasFinanceRow(req.BankOperationSubiektId, bankOperationType))
            {
                throw new SettlementException(SettlementError.UnsupportedBankOperationType,
                    $"nz__Finanse {req.BankOperationSubiektId} nie jest operacja bankowa wlasciwa dla dokumentu Typ={docType} (oczekiwany nzf_Typ={bankOperationType}: 19=wplata BP, 20=wyplata BW) - rozliczac mozna tylko z przelewem z wyciagu w tym kierunku (bank_operation_subiekt_id z /bank-operations lub /book).");
            }
            long? bankKontrahent = TryReadInt64((object)bankOp, "ObiektPowiazanyId");
            decimal bankRemaining = TryReadDecimal((object)bankOp, "WartoscBiezaca") ?? 0m;
            // (guard BankOperationExhausted jest PO skanie duplikatow - patrz nizej: po pelnym rozliczeniu
            //  przelewu 1:1 WartoscBiezaca BP = 0 i retry trafialby w 422 zamiast 409)

            // 3. Wybor wlasciwego rozrachunku. FS marketplace ma zwykle DWA rozrachunki (typ=39): wyzerowany na
            //    kupujacym + OTWARTY na platniku (Allegro Pay). NIE polegamy na PodajRozrachunek ani na indeksie
            //    kolekcji - wybieramy po OTWARTEJ KWOCIE i dopasowaniu kontrahenta do operacji bankowej (zweryfikowane
            //    na prod 2026-06: FZ zawsze 1 wiersz, FS po 2 wiersze {wyzerowany + otwarty}).
            var rozrachunki = DiscoverRozrachunki(documentSubiektId);
            if (rozrachunki.Count == 0)
            {
                throw new SettlementException(SettlementError.NoRozrachunek, $"Dokument {documentSubiektId} nie ma rozrachunku (dokument magazynowy bez platnosci?)");
            }

            // ANTI-DUPLICATE FAIL-CLOSED - PRZED guardami AlreadySettled/ContractorMismatch i po WSZYSTKICH
            // wierszach: po PELNYM rozliczeniu (typowy przypadek) retry trafial w "brak otwartej kwoty" ->
            // 422 ALREADY_SETTLED (Laravel: koniec, platnosc bledna) zamiast 409 DUPLICATE_SETTLEMENT z
            // existing_rozliczenie_id (auto-recovery). Duplikat ma pierwszenstwo nad kazdym innym guardem.
            foreach (var row in rozrachunki)
            {
                dynamic? existingRozr = null;
                try
                {
                    existingRozr = Session.FinManager.Wczytaj(row.Id);
                    ScanForExistingSettlement(existingRozr, req.BankOperationSubiektId, row.Id);
                }
                catch (DuplicateSettlementException) { throw; }
                catch (SettlementException) { throw; }
                catch (Exception ex)
                {
                    throw new SettlementException(SettlementError.ScanFailed,
                        $"Nie mozna wczytac rozrachunku {row.Id} do skanu anti-duplicate - przerwano (fail-closed).", ex);
                }
                finally
                {
                    if (existingRozr is not null) TryClose(existingRozr);
                }
            }

            // Dopiero teraz saldo operacji: po pelnym rozliczeniu przelewu 1:1 (BP = FS) WartoscBiezaca BP = 0,
            // wiec ten guard PRZED skanem duplikatow dawal retry'owi 422 BANK_OPERATION_EXHAUSTED zamiast 409.
            if (amount - bankRemaining > 0.005m)
            {
                throw new SettlementException(SettlementError.BankOperationExhausted,
                    $"Operacja bankowa {req.BankOperationSubiektId} ma dostepne saldo {bankRemaining:F2} < amount {amount:F2} (operacja czesciowo/calkowicie skonsumowana).");
            }

            var target = SettlementRules.SelectRow(rozrachunki, bankKontrahent, amount, documentSubiektId, req.BankOperationSubiektId);

            // 4. GUARD waluty (MVP=PLN).
            if (!string.IsNullOrEmpty(target.Currency) && !string.Equals(target.Currency, "PLN", StringComparison.OrdinalIgnoreCase))
            {
                throw new SettlementException(SettlementError.UnsupportedCurrency,
                    $"Rozrachunek w walucie {target.Currency} - most rozlicza tylko PLN (RozliczWaluta nieobslugiwane).");
            }
            // 5. amount vs otwarta kwota wybranego rozrachunku (czesciowe dozwolone; nadplata odrzucana).
            if (amount - target.Remaining > 0.005m)
            {
                throw new SettlementException(SettlementError.AmountExceedsRemaining,
                    $"amount {amount:F2} > pozostalo {target.Remaining:F2}", details: new { remaining = target.Remaining, requested = amount });
            }

            // Typ rozrachunku zgodny z kierunkiem dokumentu (nzf_Typ 39 naleznosc / 40 zobowiazanie) - fail-closed, przed zapisem.
            int receivableType = SettlementRules.ReceivableTypeFor(docType);
            if (!HasFinanceRow(target.Id, receivableType))
            {
                throw new SettlementException(SettlementError.SettlementNotSupported,
                    $"Rozrachunek {target.Id} dokumentu {documentSubiektId} (Typ={docType}) nie ma oczekiwanego nzf_Typ={receivableType} - rozlicz recznie w Subiekcie.");
            }

            long rozrachunekId = target.Id;
            decimal remaining = target.Remaining;
            rozrachunek = Session.FinManager.Wczytaj(rozrachunekId);

            // 6. (anti-duplicate wykonany wyzej, na wszystkich wierszach - jeden job STA, nic sie nie zmienilo)

            // 7. ROZLICZ OD STRONY ROZRACHUNKU (jedyny poprawny wariant dla metody kasowej VAT).
            dynamic? rozliczeniaCol = null;
            try
            {
                rozliczeniaCol = rozrachunek.Rozliczenia;
                // Kwota jako double (NIE decimal) - most marshaluje wszystkie kwoty pieniezne do COM
                // jako double (patrz ApplyPayment: SetCom(..., (double)payment.Amount)). decimal binduje
                // sie do VT_DECIMAL, nie do typu monetarnego oczekiwanego przez Sfere.
                dynamic finRoz = rozliczeniaCol.Rozlicz((object)bankOp, (double)amount);
                try { if (finRoz is not null) Marshal.ReleaseComObject(finRoz); } catch { /* cleanup */ }
            }
            catch (COMException cex)
            {
                throw new SettlementException(SettlementError.Internal, $"Rozlicz padl: 0x{cex.ErrorCode:X8} {cex.Message}", cex);
            }
            finally
            {
                if (rozliczeniaCol is not null) { try { Marshal.ReleaseComObject(rozliczeniaCol); } catch { /* cleanup */ } }
            }

            // 8. Zapisz NA ROZRACHUNKU (obiekt na ktorym wolano Rozlicz).
            rozrachunek.Zapisz();

            // 9. Przeladuj rozrachunek - atrybuty/RozliczenieId odswiezaja sie dopiero po reload.
            //     Reload moze rzucic transientnie (COM/sesja) - retry 2x. BEZ Thread.Sleep
            //     (jestesmy na STA workerze: sleep zablokowalby cala kolejke Sfery).
            decimal remainingAfter = remaining - amount; // best-effort fallback (PLN - dokladne)
            long newRozliczenieId = -1;
            Exception? reloadError = null;
            for (int attempt = 0; attempt < 2 && newRozliczenieId < 0; attempt++)
            {
                try
                {
                    if (rozrachunek is not null) { TryClose(rozrachunek); rozrachunek = null; }
                    rozrachunek = Session.FinManager.Wczytaj(rozrachunekId);
                    remainingAfter = TryReadDecimal((object)rozrachunek, "WartoscBiezaca") ?? remainingAfter;
                    newRozliczenieId = FindRozliczenieIdBySplata(rozrachunek, req.BankOperationSubiektId);
                }
                catch (Exception ex) { reloadError = ex; }
            }
            if (newRozliczenieId < 0)
            {
                // Rozliczenie JEST utrwalone (Zapisz przeszlo), ale nie odczytalismy RozliczenieId.
                // Surfacujemy jako Internal (nie cache'ujemy bledonego id). Klient odzyska przez retry:
                // anti-duplicate FAIL-CLOSED zwroci 409 z existing_rozliczenie_id, lub przez GET settlements.
                _logger.LogError(reloadError, "Settlement zapisany dla rozrachunku {Id}, ale RozliczenieId nieodczytany po reload (2 proby)", rozrachunekId);
                throw new SettlementException(SettlementError.Internal,
                    $"Rozliczenie rozrachunku {rozrachunekId} zostalo zapisane, ale RozliczenieId nie odczytane po przeladowaniu - retry zwroci 409 z existing_rozliczenie_id.", reloadError);
            }

            _lastInvoiceAt = DateTimeOffset.UtcNow;
            return new SettlementResponseDto(
                RozliczenieId: newRozliczenieId,
                DocumentId: $"sub_{documentSubiektId}",
                DocumentSubiektId: documentSubiektId,
                RozrachunekSubiektId: rozrachunekId,
                BankOperationSubiektId: req.BankOperationSubiektId,
                Amount: amount,
                RemainingAfter: remainingAfter,
                IsFullySettled: Math.Abs(remainingAfter) < 0.005m,
                SettledAt: _lastInvoiceAt.Value);
        }
        finally
        {
            if (bankOp is not null) TryClose(bankOp);
            if (rozrachunek is not null) TryClose(rozrachunek);
            if (dok is not null) TryClose(dok);
        }
    }

    /// <summary>
    /// FAIL-CLOSED skan: rzuca <see cref="DuplicateSettlementException"/> gdy operacja bankowa
    /// jest juz rozliczona z tym rozrachunkiem; KAZDY inny wyjatek -> SettlementException(ScanFailed).
    /// </summary>
    private void ScanForExistingSettlement(dynamic rozrachunek, long bankOperationId, long rozrachunekId)
    {
        dynamic? col = null;
        try
        {
            col = rozrachunek.Rozliczenia;
            foreach (dynamic roz in (System.Collections.IEnumerable)col)
            {
                try
                {
                    // ReadInt64OrNull RZUCA przy bledzie odczytu (TryReadInt64 polykal -> null -> "brak duplikatu"
                    // -> Rozlicz = fail-OPEN). Realny null (kompensata: nzs_IdSplaty NULL) jest tolerowany.
                    long? splataId = ReadInt64OrNull((object)roz, "SplataId");
                    if (splataId == bankOperationId)
                    {
                        // null (nie -1) gdy RozliczenieId nieodczytany: kontrakt `existing_rozliczenie_id: int | null` (spec W5).
                        long? existingRozId = ReadInt64OrNull((object)roz, "RozliczenieId");
                        throw new DuplicateSettlementException(existingRozId, rozrachunekId, bankOperationId);
                    }
                }
                finally { try { Marshal.ReleaseComObject(roz); } catch { /* cleanup */ } }
            }
        }
        catch (DuplicateSettlementException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "ScanForExistingSettlement padl (rozrachunek={RozrachunekId}, bankOp={BankOp}) - fail-closed", rozrachunekId, bankOperationId);
            throw new SettlementException(SettlementError.ScanFailed,
                "Skan anti-duplicate rozliczen padl - przerwano (fail-closed, by NIE dopuscic podwojnego rozliczenia).", ex);
        }
        finally
        {
            if (col is not null) { try { Marshal.ReleaseComObject(col); } catch { /* cleanup */ } }
        }
    }

    /// <summary>Zwraca RozliczenieId linii o SplataId==bankOperationId, lub -1.</summary>
    private long FindRozliczenieIdBySplata(dynamic rozrachunek, long bankOperationId)
    {
        dynamic? col = null;
        long found = -1;
        try
        {
            col = rozrachunek.Rozliczenia;
            foreach (dynamic roz in (System.Collections.IEnumerable)col)
            {
                try
                {
                    long? splataId = TryReadInt64((object)roz, "SplataId");
                    if (splataId == bankOperationId)
                    {
                        found = TryReadInt64((object)roz, "RozliczenieId") ?? -1;
                        break; // jedna operacja = max jedno powiazanie z danym rozrachunkiem
                    }
                }
                finally { try { Marshal.ReleaseComObject(roz); } catch { /* cleanup */ } }
            }
        }
        finally
        {
            if (col is not null) { try { Marshal.ReleaseComObject(col); } catch { /* cleanup */ } }
        }
        return found;
    }

    /// <summary>
    /// Odczytuje rozrachunki dokumentu z nz__Finanse (FinManager.OtworzKolekcje po nzf_IdDokumentAuto).
    /// FS marketplace ma zwykle 2 rozrachunki typ=39 (wyzerowany kupujacy + otwarty platnik); FZ zawsze 1
    /// (typ=40). Zwraca (id, pozostalo, kontrahent, waluta) per wiersz - wybor wlasciwego robi wolajacy.
    /// </summary>
    private List<SettlementRow> DiscoverRozrachunki(long documentSubiektId)
    {
        var rows = new List<SettlementRow>();
        dynamic? col = null;
        try
        {
            col = Session.FinManager.OtworzKolekcje($"nzf_IdDokumentAuto={documentSubiektId} AND nzf_Typ IN (39, 40)", "");
            foreach (dynamic r in (System.Collections.IEnumerable)col)
            {
                try
                {
                    rows.Add(new SettlementRow(
                        ToInt64(r.Identyfikator),
                        TryReadDecimal((object)r, "WartoscBiezaca") ?? 0m,
                        TryReadInt64((object)r, "ObiektPowiazanyId"),
                        TryReadString((object)r, "Waluta")));
                }
                finally { try { Marshal.ReleaseComObject(r); } catch { /* cleanup */ } }
            }
        }
        finally
        {
            if (col is not null) { try { Marshal.ReleaseComObject(col); } catch { /* cleanup */ } }
        }
        return rows;
    }

    private SettlementStateResponseDto? GetSettlementsCore(long documentSubiektId)
    {
        // 1. Istnienie dokumentu (404 gdy brak).
        dynamic? dok = null;
        try { dok = Session.SuDokumentyManager.WczytajDokument(documentSubiektId); }
        catch (Exception ex)
        {
            if (!IsSessionAlive()) throw new SettlementException(SettlementError.ScanFailed, $"Sesja Sfery niedostepna przy odczycie dokumentu {documentSubiektId} - ponow pozniej.", ex);
            _logger.LogInformation(ex, "GetSettlements: dokument {Id} nie znaleziony", documentSubiektId);
            return null;
        }
        try { if (dok is null) return null; }
        finally { if (dok is not null) TryClose(dok); }

        // 2. Rozrachunki dokumentu. `settlements` = SUMA rozliczen ze WSZYSTKICH wierszy (FS marketplace ma
        //    2 wiersze typ-39: wyzerowany kupujacy + platnik); naglowek (rozrachunek_subiekt_id/original/
        //    remaining) z wiersza OTWARTEGO (max pozostalo), a gdy wszystkie zamkniete - z tego, ktory ma
        //    najswiezsze rozliczenie. Wczesniej po pelnym rozliczeniu naglowek+lista mogly pochodzic z
        //    wiersza kupujacego (kolejnosc DB) -> replay idempotencji nie znajdowal swiezego RozliczenieId.
        var rozrachunki = DiscoverRozrachunki(documentSubiektId);
        if (rozrachunki.Count == 0)
        {
            throw new SettlementException(SettlementError.NoRozrachunek, $"Dokument {documentSubiektId} nie ma rozrachunku");
        }

        var lines = new List<SettlementLineDto>();
        // DataOstatniejSplaty to NIE data rozliczenia (CHM: pozniejsza z dat powstania rozrachunku/splaty - oba
        // wiersze FS maja ja rowna), wiec "najswiezszy" wiersz wybieramy po max RozliczenieId jego linii.
        (long Id, decimal Original, decimal Remaining, DateTimeOffset? LastSettlement, long MaxRozId)? header = null;
        foreach (var row in rozrachunki)
        {
            dynamic? rozrachunek = null;
            dynamic? col = null;
            try
            {
                rozrachunek = Session.FinManager.Wczytaj(row.Id);
                long rozrachunekId = ToInt64(rozrachunek.Identyfikator);
                decimal original = TryReadDecimal((object)rozrachunek, "WartoscPoczatkowa") ?? 0m;
                decimal remaining = TryReadDecimal((object)rozrachunek, "WartoscBiezaca") ?? 0m;
                DateTimeOffset? lastSettlement = TryReadDate((object)rozrachunek, "DataOstatniejSplaty");

                long rowMaxRozId = -1;
                col = rozrachunek.Rozliczenia;
                foreach (dynamic roz in (System.Collections.IEnumerable)col)
                {
                    try
                    {
                        long rozId = TryReadInt64((object)roz, "RozliczenieId") ?? -1;
                        if (rozId > rowMaxRozId) rowMaxRozId = rozId;
                        lines.Add(new SettlementLineDto(
                            RozliczenieId: rozId,
                            Amount: TryReadDecimal((object)roz, "Kwota") ?? 0m,
                            SettledAt: TryReadDate((object)roz, "Data"),
                            SplataSubiektId: TryReadInt64((object)roz, "SplataId"),
                            DlugSubiektId: TryReadInt64((object)roz, "DlugId"),
                            Type: (int?)TryReadInt64((object)roz, "Typ")));
                    }
                    finally { try { Marshal.ReleaseComObject(roz); } catch { /* cleanup */ } }
                }

                bool isOpen = remaining > 0.005m;
                bool headerIsOpen = header is { Remaining: > 0.005m };
                bool better = header is null
                    || (isOpen && (!headerIsOpen || remaining > header.Value.Remaining))
                    || (!isOpen && !headerIsOpen && rowMaxRozId > header.Value.MaxRozId);
                if (better) header = (rozrachunekId, original, remaining, lastSettlement, rowMaxRozId);
            }
            finally
            {
                if (col is not null) { try { Marshal.ReleaseComObject(col); } catch { /* cleanup */ } }
                if (rozrachunek is not null) TryClose(rozrachunek);
            }
        }

        var h = header!.Value;
        return new SettlementStateResponseDto(
            DocumentId: $"sub_{documentSubiektId}",
            DocumentSubiektId: documentSubiektId,
            RozrachunekSubiektId: h.Id,
            OriginalAmount: h.Original,
            RemainingAmount: h.Remaining,
            IsFullySettled: rozrachunki.All(r => r.Remaining <= 0.005m),
            LastSettlementAt: lines.Count > 0 ? lines.Max(l => l.SettledAt) ?? h.LastSettlement : h.LastSettlement,
            Settlements: lines);
    }

    private void DeleteSettlementCore(long documentSubiektId, long rozliczenieId)
    {
        // 1. Istnienie dokumentu.
        dynamic? dok = null;
        try { dok = Session.SuDokumentyManager.WczytajDokument(documentSubiektId); }
        catch (Exception ex) { throw new SettlementException(SettlementError.DocumentNotFound, $"Dokument {documentSubiektId} nie istnieje", ex); }
        try { if (dok is null) throw new SettlementException(SettlementError.DocumentNotFound, $"Dokument {documentSubiektId} nie istnieje"); }
        finally { if (dok is not null) TryClose(dok); }

        // 2. Rozliczenie moze byc na ktorymkolwiek rozrachunku dokumentu (FS = 2 rozrachunki) - szukamy po wszystkich.
        var rozrachunki = DiscoverRozrachunki(documentSubiektId);
        if (rozrachunki.Count == 0)
        {
            throw new SettlementException(SettlementError.SettlementNotFound, $"Rozliczenie {rozliczenieId} nie istnieje dla dokumentu {documentSubiektId}");
        }

        foreach (var row in rozrachunki)
        {
            dynamic? rozrachunek = null;
            dynamic? col = null;
            dynamic? target = null;
            try
            {
                rozrachunek = Session.FinManager.Wczytaj(row.Id);
                col = rozrachunek.Rozliczenia;
                foreach (dynamic roz in (System.Collections.IEnumerable)col)
                {
                    long rozId = TryReadInt64((object)roz, "RozliczenieId") ?? -1;
                    if (rozId == rozliczenieId) { target = roz; break; } // NIE zwalniamy - do Usun
                    try { Marshal.ReleaseComObject(roz); } catch { /* cleanup */ }
                }

                if (target is not null)
                {
                    try { target.Usun(); }
                    catch (COMException cex)
                    {
                        var inner = Marshal.GetExceptionForHR(cex.ErrorCode);
                        throw new SettlementException(SettlementError.Internal, $"Usun rozliczenia padl: 0x{cex.ErrorCode:X8} {inner?.Message ?? cex.Message}", cex);
                    }
                    finally { try { Marshal.ReleaseComObject(target); } catch { /* cleanup */ } target = null; }

                    rozrachunek.Zapisz();
                    _lastInvoiceAt = DateTimeOffset.UtcNow;
                    return; // znaleziono i usunieto
                }
            }
            finally
            {
                if (target is not null) { try { Marshal.ReleaseComObject(target); } catch { /* cleanup */ } }
                if (col is not null) { try { Marshal.ReleaseComObject(col); } catch { /* cleanup */ } }
                if (rozrachunek is not null) TryClose(rozrachunek);
            }
        }

        throw new SettlementException(SettlementError.SettlementNotFound, $"Rozliczenie {rozliczenieId} nie istnieje dla dokumentu {documentSubiektId}");
    }

    private IReadOnlyList<BankOperationDto> QueryBankOperationsCore(BankOperationQueryRequestDto request, CancellationToken ct)
    {
        // Filtr po KOLUMNIE DB nzf_Typ (NIE FinDokument.Typ - od v1.17 enum Sfery != nzf_Typ).
        // 19 = BP (wplata), 20 = BW (wyplata).
        var conditions = new List<string>();
        var dir = request.Direction?.Trim().ToLowerInvariant();
        if (dir == "in") conditions.Add("nzf_Typ = 19");
        else if (dir == "out") conditions.Add("nzf_Typ = 20");
        else conditions.Add("nzf_Typ IN (19, 20)");

        if (!string.IsNullOrWhiteSpace(request.From) && IsIsoDate(request.From))
            conditions.Add($"nzf_Data >= '{request.From}'");
        if (!string.IsNullOrWhiteSpace(request.To) && IsIsoDate(request.To))
            conditions.Add($"nzf_Data <= '{request.To}'");

        string filter = string.Join(" AND ", conditions);
        int limit = Math.Clamp(request.Limit > 0 ? request.Limit : 200, 1, 1000);

        var results = new List<BankOperationDto>();
        dynamic? kolekcja = null;
        try
        {
            kolekcja = Session.FinManager.OtworzKolekcje(filter, "nzf_Data DESC");
            // Anulowanie sprawdzane przed pobraniem każdego elementu (CancellableEnumeration) - po rozłączeniu klienta job zwalnia STA.
            foreach (dynamic op in CancellableEnumeration.Each((System.Collections.IEnumerable)kolekcja, ct))
            {
                try
                {
                    decimal? remaining = TryReadDecimal((object)op, "WartoscBiezaca");
                    if (request.UnsettledOnly && (remaining ?? 0m) <= 0.005m)
                    {
                        continue;
                    }

                    long? typ = TryReadInt64((object)op, "Typ");
                    string direction = typ switch { 19 => "in", 20 => "out", _ => "unknown" };
                    DateTimeOffset? data = TryReadDate((object)op, "Data");

                    results.Add(new BankOperationDto(
                        SubiektId: ToInt64(op.Identyfikator),
                        Direction: direction,
                        Date: data?.ToString("yyyy-MM-dd"),
                        Amount: TryReadDecimal((object)op, "WartoscPoczatkowa"),
                        Remaining: remaining,
                        ContractorId: TryReadInt64((object)op, "ObiektPowiazanyId"),
                        Title: TryReadString((object)op, "Tytulem"),
                        Number: TryReadString((object)op, "NumerPelny")));

                    if (results.Count >= limit)
                    {
                        break;
                    }
                }
                finally { try { Marshal.ReleaseComObject(op); } catch { /* cleanup */ } }
            }
        }
        finally
        {
            if (kolekcja is not null) { try { Marshal.ReleaseComObject(kolekcja); } catch { /* cleanup */ } }
        }

        return results;
    }

    /// <summary>
    /// Otwarte naleznosci (rozrachunki sprzedazy nzf_Typ=39 z otwartym saldem) w oknie kwoty - kandydaci do
    /// dopasowania z przelewem. Most NIE matchuje - zwraca okno; dopasowanie robi klient.
    ///
    /// PERF (fix prod v0.11.0: 35s / timeout &gt;90s -&gt; &lt;kilka s): WSZYSTKIE predykaty (kwota/waluta/kontrahent/data)
    /// ida do filtra OtworzKolekcje (raw kolumny nz__Finanse, jak /bank-operations), wiec Sfera filtruje po stronie
    /// BAZY i zwraca MALA kolekcje (dziesiatki) - zamiast enumerowac ~30k rozrachunkow typ-39 i filtrowac w pamieci.
    /// Kolumny zweryfikowane w zrzucie schematu InsERT 1.88 (Skrypty_SQL/.../dbo.nz__Finanse.sql, MS_Description):
    ///  - nzf_Wartosc (money) = "Wartosc pozostala do zaplacenia ... przeliczona na zlotowki" (= COM WartoscBiezaca,
    ///    PLN); dla typ-39 maleje z rozliczeniami (CK_..._WartoscRozrachunku: nzf_Wartosc&lt;=nzf_WartoscPierwotna),
    ///    wiec nzf_Wartosc&gt;0 = otwarty, a porownania = okno kwoty. Pierwotna to nzf_WartoscPierwotna.
    ///  - nzf_IdWaluty (char(3), FK sl_Waluta) = waluta; nzf_IdObiektu = kontrahent; nzf_Data = data dokumentu.
    /// Wartosci wstawiane wprost (decimal/long/ISO-data) - bez ryzyka injekcji (numeryczne / data IsIsoDate-walidowana,
    /// jak interpolacja w /bank-operations). DTO skladamy z atrybutow COM (te same co wczesniej).
    /// </summary>
    // Wspolny rdzen dla open-receivables (nzfTyp=39, naleznosci) i open-payables (nzfTyp=40, zobowiazania).
    // Jedyna roznica miedzy stronami to nzf_Typ; okno kwoty/kontrahent/data/search + ResolveContractor + scan-cap
    // sa identyczne (rozrachunek zakupu i sprzedazy maja ten sam ksztalt atrybutow FinDokument).
    private IReadOnlyList<OpenReceivableDto> QueryOpenSettlementsCore(int nzfTyp, OpenReceivablesQueryRequestDto request, CancellationToken ct)
    {
        int limit = Math.Clamp(request.Limit > 0 ? request.Limit : 50, 1, 200);

        // Server-side: typ=nzfTyp (39=naleznosc / 40=zobowiazanie), otwarte (nzf_Wartosc>0), PLN; + okno kwoty / kontrahent / data gdy podane.
        var conditions = new List<string> { $"nzf_Typ = {nzfTyp}", "nzf_Wartosc > 0", "nzf_IdWaluty = 'PLN'" };
        if (request.MinAmount is { } min) conditions.Add($"nzf_Wartosc >= {min.ToString(CultureInfo.InvariantCulture)}");
        if (request.MaxAmount is { } max) conditions.Add($"nzf_Wartosc <= {max.ToString(CultureInfo.InvariantCulture)}");
        if (request.ContractorId is { } kh) conditions.Add($"nzf_IdObiektu = {kh}");
        if (IsIsoDate(request.From)) conditions.Add($"nzf_Data >= '{request.From}'");
        if (IsIsoDate(request.To)) conditions.Add($"nzf_Data <= '{request.To}'");

        // Wyszukiwarka FV (v0.14.0) - rdzen fixu perf: zamiast COM Kontrahenci.Wczytaj per wiersz (O(zbior)),
        // pre-resolve pasujacych kontrahentow SQL-em (LIKE nazwa/NIP) i ZAWEZ OtworzKolekcje przez nzf_IdObiektu
        // IN (...). Wtedy zwracane sa TYLKO wiersze pasujacych kontrahentow (maly zbior) -> ResolveContractor
        // wolane garstke razy. contractorScope == true => match po kontrahencie zalatwiony SQL-em.
        // Pusty wynik SQL (fraza to numer FV, nie nazwa) => contractorScope == false => number-path: pelny skan
        // z TANIM number-checkiem (bez COM Kontrahenci.Wczytaj dla nie-matchy), bounded scan-capem.
        bool searchActive = !string.IsNullOrWhiteSpace(request.Search);
        bool contractorScope = false;
        if (searchActive)
        {
            var matchIds = FindOpenReceivableContractorIds(request.Search!.Trim());
            if (matchIds.Count > 0)
            {
                contractorScope = true;
                conditions.Add($"nzf_IdObiektu IN ({string.Join(",", matchIds)})");
            }
        }
        string filter = string.Join(" AND ", conditions);

        // Bound liczby PRZESKANOWANYCH wierszy (NIE tylko dopasowanych). Krytyczne dla wyszukiwarki (Search):
        // tam NIE ma okna kwoty, wiec gdy fraza pasuje do malo/zero wierszy, petla bez capa dobijala do konca
        // calego zbioru otwartych naleznosci w oknie 'from' - z jednym COM Kontrahenci.Wczytaj per wiersz na
        // wspoldzielonym STA (te same kolejce co FS/KFS/PZ + ksiegowanie). Sortowanie nzf_Data DESC => cap
        // zachowuje NAJNOWSZE wiersze (akceptowalne dla operatorskiego search). 1000 = ten sam sufit co QueryInvoices.
        int scanCap = 1000;
        int scanned = 0;
        bool scanCapHit = false;

        var results = new List<OpenReceivableDto>();
        dynamic? kolekcja = null;
        try
        {
            kolekcja = Session.FinManager.OtworzKolekcje(filter, "nzf_Data DESC");
            // Anulowanie sprawdzane przed pobraniem każdego elementu (CancellableEnumeration) - po rozłączeniu klienta job zwalnia STA.
            foreach (dynamic roz in CancellableEnumeration.Each((System.Collections.IEnumerable)kolekcja, ct))
            {
                try
                {
                    // Cap na SKAN (przed ResolveContractor) - bounduje COM round-trips, nie tylko wynik.
                    if (scanned >= scanCap) { scanCapHit = true; break; }
                    scanned++;

                    // Wartosci juz przefiltrowane po stronie bazy - tu tylko skladamy DTO z atrybutow COM.
                    decimal remaining = TryReadDecimal((object)roz, "WartoscBiezaca") ?? 0m;  // PLN (= nzf_Wartosc)
                    // Wartosc pierwotna (WartoscPoczatkowa = nzf_WartoscPierwotna, PLN brutto) - calkowita kwota FV.
                    // remaining < original => czesciowo juz rozliczona. 0 gdy nie udalo sie odczytac (degraduje lagodnie).
                    decimal original = TryReadDecimal((object)roz, "WartoscPoczatkowa") ?? 0m;
                    string cur = (TryReadString((object)roz, "Waluta") ?? "PLN").Trim().ToUpperInvariant();
                    if (cur.Length == 0) cur = "PLN";
                    long? contractorId = TryReadInt64((object)roz, "ObiektPowiazanyId");

                    // DokumentZrodlowyId = nzf_IdDokumentAuto (id dok. handlowego) - klucz do POST /settlements.
                    // Bez dokumentu nie ma czego rozliczac -> pomijamy (np. rozrachunek reczny bez dok. zrodlowego).
                    long? docId = TryReadInt64((object)roz, "DokumentZrodlowyId");
                    if (!docId.HasValue || docId.Value <= 0) continue;

                    // NumerPelny rozrachunku = numer dokumentu zrodlowego ("FS 101/05/2026"); doc_type = prefiks
                    // (COM Typ != nzf_Typ od GT 1.17, wiec etykiety NIE bierzemy z Typ).
                    string number = TryReadString((object)roz, "NumerPelny") ?? "";
                    string docType = number.Length > 0 ? number.Split(' ', 2)[0] : "";

                    // Data dokumentu (nzf_Data, COM atrybut "Data") -> ISO yyyy-MM-dd. null gdy nieczytelna.
                    string? date = TryReadDate((object)roz, "Data")?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

                    // Wyszukiwarka (v0.14.0): gdy search aktywny ALE nie zawezilismy po kontrahencie (SQL nic nie
                    // zwrocil => fraza to numer FV), filtruj TANIO po samym numerze PRZED COM ResolveContractor.
                    // To eliminuje Kontrahenci.Wczytaj dla wszystkich nie-pasujacych wierszy (rdzen fixu perf).
                    // Gdy contractorScope==true, IN juz zawezil zbior do pasujacych kontrahentow - wszystkie wiersze sa matchami.
                    if (searchActive && !contractorScope
                        && !OpenReceivableFields.MatchesSearch(request.Search, number, null, null))
                    {
                        continue;
                    }

                    // Nazwa + NIP jednym Wczytaj (NIE dwoma). Wolane DOPIERO po przejsciu filtra search -> tylko dla matchy.
                    var (contractorName, contractorNip) = ResolveContractor(contractorId);

                    results.Add(new OpenReceivableDto(
                        DocumentId: $"sub_{docId.Value}",
                        DocumentSubiektId: docId.Value,
                        DocType: docType,
                        Currency: cur,
                        Remaining: remaining,
                        ContractorId: contractorId,
                        ContractorName: contractorName,
                        Number: number,
                        Date: date,
                        Original: original,
                        Nip: contractorNip));

                    if (results.Count >= limit) break;
                }
                finally { try { Marshal.ReleaseComObject(roz); } catch { /* cleanup */ } }
            }
        }
        finally
        {
            if (kolekcja is not null) { try { Marshal.ReleaseComObject(kolekcja); } catch { /* cleanup */ } }
        }

        // Nie milcz o ucietym skanie - operator moze nie widziec starszej FV poza capem (sygnal: zaweź 'search'/'from').
        if (scanCapHit)
        {
            // Rozroznij strone wg nzfTyp - inaczej payables (40) logowalyby sie jako receivables (mylace przy diagnozie).
            string label = nzfTyp == 40 ? "QueryOpenPayables" : "QueryOpenReceivables";
            _logger.LogWarning("{Label}: scan cap {ScanCap} osiagniety (search='{Search}', from='{From}') - " +
                "starsze wiersze poza capem pominiete; zaweź fraze lub okno daty.", label, scanCap, request.Search, request.From);
        }

        return results;
    }

    /// <summary>
    /// Nazwa + NIP kontrahenta po ObiektPowiazanyId (jeden odczyt -> Nazwa + NIP; od v0.21.7 SQL z adr__Ewid, awaria -> Kontrahenci.Wczytaj).
    /// Best-effort jak MapDokumentToQueryItem: blad/nie-kontrahent -> (null, null) (NIE wywala listingu).
    /// Wolane na STA workerze, tylko dla wierszy w oknie (&lt;= limit), wiec N+1 jest ograniczone. NIP null dla
    /// osob prywatnych (B2C). Jeden odczyt na oba pola - nie dublujemy Wczytaj.
    /// </summary>
    private (string? Name, string? Nip) ResolveContractor(long? contractorId)
    {
        if (!contractorId.HasValue) return (null, null);
        // Jeden odczyt (ReadContractorNipName: SQL, awaria -> Wczytaj z Zamknij + ReleaseComObject); NIP normalizowany ''->null (B2C) przez
        // OpenReceivableFields.NormalizeNip - logika wydzielona i pokryta testem jednostkowym (metoda COM/windows-only).
        var (nip, name) = ReadContractorNipName(contractorId.Value, "QueryOpenReceivables");
        return (name, OpenReceivableFields.NormalizeNip(nip));
    }

    private static bool IsIsoDate(string? date) =>
        !string.IsNullOrWhiteSpace(date)
        && DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    private static DateTimeOffset? TryReadDate(object target, string propName)
    {
        try
        {
            object? raw = target.GetType().InvokeMember(propName,
                BindingFlags.GetProperty | BindingFlags.Instance | BindingFlags.Public,
                null, target, Array.Empty<object>());
            return raw is null ? null : new DateTimeOffset(Convert.ToDateTime(raw));
        }
        catch { return null; }
    }

    private InvoiceResponseDto CreateCorrectionCore(long sourceSubiektId, InvoiceCorrectionRequestDto request)
    {
        // Magazyn KFS = magazyn źródłowej FS (dok_MagId). Subiekt bierze dok_MagId z magazynu
        // SESJI (Subiekt.MagazynId) w chwili Zapisz() - tak samo jak FS/PZ (v0.7.50). NaPodstawie()
        // kopiuje pozycje, ale NIE dziedziczy magazynu dokumentu. Bez jawnego ustawienia magazynu
        // sesji KFS ląduje na domyślnym magazynie roboczym operatora zamiast cofać towar z magazynu,
        // z którego FS go wydała (bug: korekty wpadały na nowy magazyn zamiast na magazyn FS).
        //
        // Twardy set (NIE cichy fallback na magazyn sesji - to BYŁ bug): gdy nie da się odczytać
        // dok_MagId źródłowej FS, fail-loud (retry job) zamiast wystawić KFS na zły magazyn.
        // KFSn (SourceIsExternal) nie ma dokumentu źródłowego w bazie - zostaje magazyn sesji.
        // Anti-duplicate po external_reference w Uwagach (jak FS/PZ/MM) - Uwagi KFS
        // zawsze zawierają "ref: <external_reference>" (niżej), więc pre-check chroni
        // przed podwójną korektą przy retry z innym Idempotency-Key (audyt 2026-06-10).
        // Fail-closed (v0.20.0): awaria skanu rzuca DuplicateCheckUnavailableException (503) - KFS NIE powstaje.
        var existingKfs = FindExistingDocumentByReference(request.ExternalReference, DokTyp.KFS);
        if (existingKfs is not null)
        {
            throw new DuplicateInvoiceException(existingKfs.Id, existingKfs.Number, request.ExternalReference);
        }

        int? prevWarehouse = null;
        if (!request.SourceIsExternal)
        {
            int sourceWarehouse = ReadDocumentWarehouseIdOrThrow(sourceSubiektId);
            prevWarehouse = SetSessionWarehouse(sourceWarehouse);
        }

        // DodajKFS W try (jak FS/PZ): gdy rzuci po SetSessionWarehouse, finally musi przywrocic
        // magazyn sesji - inaczej kolejne FS/PZ bez warehouse_subiekt_id laduja na magazynie tej FS.
        dynamic? kfs = null;
        try
        {
            kfs = request.SourceIsExternal
                ? Session.SuDokumentyManager.DodajKFSn()
                : Session.SuDokumentyManager.DodajKFS();

            if (!request.SourceIsExternal)
            {
                // Powiązanie ze źródłowym FS: NaPodstawie(int) - DispId 166. DoDokumentuId
                // jest read-only w Sferze (TargetParameterCountException przy SetProperty).
                // NaPodstawie automatycznie kopiuje pozycje z FS do KFS - modyfikujemy je
                // niżej przez IloscJmPoKorekcie zamiast dodawać własne ujemne pozycje.
                kfs.NaPodstawie((int)sourceSubiektId);
            }
            else
            {
                // KFSn = korekta do dokumentu nieistniejącego w bazie (zewnętrzny FS).
                // Tu nie ma pozycji do skopiowania, ręcznie podajemy referencję.
                if (!string.IsNullOrEmpty(request.SourceInvoiceNumber))
                {
                    SetComProperty(kfs, "DoDokumentuNumerPelny", request.SourceInvoiceNumber);
                }
                if (!string.IsNullOrEmpty(request.SourceInvoiceDate))
                {
                    // TryParseExact spójnie z resztą dat (kontroler waliduje format, to defensywa).
                    if (!DateTime.TryParseExact(request.SourceInvoiceDate, "yyyy-MM-dd",
                            CultureInfo.InvariantCulture, DateTimeStyles.None, out var sourceDate))
                    {
                        throw new InvalidOperationException(
                            $"Nieprawidłowy format source_invoice_date '{request.SourceInvoiceDate}' (oczekiwane YYYY-MM-DD).");
                    }
                    SetComProperty(kfs, "DoDokumentuDataWystawienia", sourceDate);
                }
            }

            kfs.LiczonyOdCenBrutto = true;

            // Mapowanie request.Lines: dla kazdej linii z EAN szukamy pozycji w skopiowanych
            // pozycjach KFS i ustawiamy IloscJmPoKorekcie. KFS po NaPodstawie() NIE POZWALA
            // dodawac nowych pozycji (Pozycje.Dodaj/DodajUslugeJednorazowa rzucaja COMException).
            //
            // Linia z `Ean==null` to korekta uslugi jednorazowej (np. zwrot wysylki) - szukamy
            // pozycji z UslugaJednorazowa==true, opcjonalnie matchujac po nazwie (UslJednNazwa).
            // Pozycje bez matchu = blad walidacji - lepiej fail-fast niz wystawic KFS bez
            // prawidlowych korekt.
            var unmatched = new List<string>();
            // Pozycje juz skorygowane - dwie linie na ten sam towar (FS z powtorzonym EAN) MUSZA trafic
            // w dwie rozne pozycje; wczesniej obie nadpisywaly pierwsza (KFS zanizal zwrot bez bledu).
            var usedPositions = new HashSet<int>();
            foreach (var line in request.Lines)
            {
                if (request.SourceIsExternal)
                {
                    unmatched.Add($"line ean={line.Ean ?? "<null>"} name='{line.NameFallback}' qty={line.QuantityChange}");
                    continue;
                }

                bool matched;
                if (string.IsNullOrEmpty(line.Ean))
                {
                    matched = TryAdjustServicePosition(kfs, line.NameFallback, line.QuantityChange, usedPositions);
                }
                else
                {
                    matched = TryAdjustExistingPosition(kfs, line.Ean, line.QuantityChange, usedPositions);
                }

                if (!matched)
                {
                    unmatched.Add($"line ean={line.Ean ?? "<null>"} name='{line.NameFallback}' qty={line.QuantityChange}");
                }
            }

            if (unmatched.Count > 0)
            {
                throw new InvalidCorrectionException(
                    "KFS: nie udalo sie zmapowac " + unmatched.Count + " linii na pozycje skopiowane z FS. " +
                    "KFS po NaPodstawie() nie pozwala dodawac nowych pozycji - kazda linia musi pasowac " +
                    "do istniejacej pozycji FS po Towar.Identyfikator. Niezmapowane: " +
                    string.Join("; ", unmatched));
            }

            kfs.Uwagi = BuildUwagiWithReference($"Korekta: {request.Reason}", request.ExternalReference);

            // issue_date korekty - wcześniej cicho ignorowane (audyt pkt 4). Set tylko gdy
            // data inna niż dzisiejsza; po NaPodstawie(), żeby nic jej nie nadpisało.
            SetDocumentDateIfBackdated(kfs, "DataWystawienia", request.IssueDate);

            // KFS payment: po NaPodstawie() Sfera defaultowo wpisuje
            // PlatnoscGotowkaKwota = total korekty (z SuDokument_PlatnoscGotowkaKwota.htm:
            // "Domyslnie wartosc maksymalna jest wstawiona w pole platnosc gotowka").
            // Dla zwrotow Allegro to mylace - klient otrzymal pieniadze przelewem,
            // a Subiekt pokazuje "Zaplacono gotowka". Zerujemy gotowke i ustawiamy
            // wlasciwy atrybut (PlatnoscPrzelewKwota / PlatnoscKartaKwota / ...).
            //
            // Pomijamy gdy Payment == null - zachowanie kompatybilne z legacy klientami
            // ktorzy nie wysylaja payment field.
            if (request.Payment is not null)
            {
                ApplyCorrectionPayment(kfs, request.Payment);
            }

            // Kontrahent KFS = kontrahent (płatnik, dok_PlatnikId; CHM SuDokument_KontrahentId) FS źródłowej,
            // odziedziczony przez NaPodstawie. Odczyt PRZED Zapisz (zero ryzyka "zapisany + 500"), best-effort:
            // TryGetLong połyka; fallback po Zapisz tym samym helperem; nieodczytane -> 0 (sentinel "nieznany").
            // Do v0.18.0 zwracaliśmy zawsze 0, a klient zapisywał to jako kontrahenta dokumentu (spec W4).
            long? contractorId = TryGetLong(kfs, "KontrahentId");

            kfs.Zapisz();

            long subiektId = ToInt64(kfs.Identyfikator);
            string number = (string)kfs.NumerPelny;
            var issuedAt = DateTimeOffset.UtcNow;
            _lastInvoiceAt = issuedAt;

            // Fallback po Zapisz takze gdy przed zapisem bylo 0 (nie tylko null) - Sfera moze wypelniac platnika
            // dopiero przy zapisie (na COM niezweryfikowane). TryGetLong polyka - nic tu nie rzuca.
            if (contractorId is null or 0) contractorId = TryGetLong(kfs, "KontrahentId");
            if (contractorId is null or 0)
                _logger.LogWarning("KFS {Number} (id={Id}): KontrahentId nieodczytany przed i po Zapisz - contractor_subiekt_id=0 (nieznany)", number, subiektId);

            string? pdfBase64 = TryGeneratePdf(kfs, subiektId);

            // Patrz komentarz w CreateInvoiceCore - hard fail przy braku totals.
            var totals = ReadDocumentTotalsOrThrow(kfs, subiektId, number);

            return new InvoiceResponseDto(
                Id: $"sub_{subiektId}",
                SubiektId: subiektId,
                Number: number,
                IssuedAt: issuedAt,
                ContractorSubiektId: contractorId ?? 0,
                Totals: totals,
                PdfUrl: null,
                PdfBase64: pdfBase64);
        }
        finally
        {
            TryClose(kfs);
            RestoreSessionWarehouse(prevWarehouse);
        }
    }

    /// <summary>
    /// Odczytuje magazyn (dok_MagId) dokumentu źródłowego przez bezpośredni SqlConnection -
    /// Sfera ComObject (Subiekt.Baza.PolaczenieAdoNet) nie binduje CreateCommand (patrz QueryAsync).
    /// Hard fail gdy nieczytelne: KFS MUSI cofać towar z magazynu źródłowej FS; cichy fallback na
    /// magazyn sesji jest dokładnie tym bugiem, który ta metoda eliminuje. sourceSubiektId == dok_Id
    /// (to samo id przekazywane do WczytajDokument/NaPodstawie).
    /// </summary>
    private int ReadDocumentWarehouseIdOrThrow(long documentId)
    {
        try
        {
            var connStr = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder
            {
                DataSource = _options.Server,
                InitialCatalog = _options.Database,
                UserID = _options.DbUser,
                Password = _options.DbPassword,
                TrustServerCertificate = true,
                ConnectTimeout = 10,
            }.ToString();

            using var conn = new Microsoft.Data.SqlClient.SqlConnection(connStr);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT dok_MagId FROM dok__Dokument WHERE dok_Id = @id";
            cmd.Parameters.AddWithValue("@id", documentId);
            cmd.CommandTimeout = 10;
            var result = cmd.ExecuteScalar();

            if (result == null || result == DBNull.Value)
            {
                throw new InvalidOperationException(
                    $"Nie znaleziono dok_MagId dla dokumentu źródłowego dok_Id={documentId} - " +
                    "KFS nie może ustalić magazynu źródłowej FS.");
            }

            int warehouseId = Convert.ToInt32(result);
            if (warehouseId <= 0)
            {
                // mag_Id w sl_Magazyn startuje od 1 - wartość ≤0 to anomalia danych, nie ciche
                // SetSessionWarehouse(0). Fail-loud zamiast wystawiać KFS na nieokreślony magazyn.
                throw new InvalidOperationException(
                    $"dok_MagId={warehouseId} dla dokumentu źródłowego dok_Id={documentId} jest nieprawidłowy " +
                    "(oczekiwane mag_Id ≥ 1) - KFS nie może ustalić magazynu źródłowej FS.");
            }

            return warehouseId;
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"Odczyt magazynu (dok_MagId) dokumentu źródłowego dok_Id={documentId} nie powiódł się: {ex.Message}",
                ex);
        }
    }

    /// <summary>
    /// Odczytuje totals (net/vat/gross) z zapisanego dokumentu. Hard fail jeśli WartoscBrutto
    /// nieczytelne - FV jest w bazie Subiekta ale Bridge nie może wiarygodnie raportować kwot.
    /// Lepszy 5xx niż zwracać Laravelowi nieprawdziwe sumy z request payloadu (Subiekt mógł
    /// wyliczyć inaczej dla mieszanych stawek VAT lub zaokrągleń per pozycja).
    /// </summary>
    private InvoiceTotalsDto ReadDocumentTotalsOrThrow(dynamic document, long subiektId, string number)
    {
        decimal? grossOpt = TryReadDecimal(document, "WartoscBrutto");
        if (grossOpt is not decimal gross)
        {
            _logger.LogError(
                "Sfera nie zwróciła WartoscBrutto po Zapisz() dla {Number} (subiekt_id={SubiektId}). " +
                "FV jest w bazie Subiekta - sprawdź ręcznie.", number, subiektId);
            throw new InvalidOperationException(
                $"Nie można odczytać WartoscBrutto dla zapisanego dokumentu {number}. " +
                "Możliwa zmiana nazwy pola w wersji Subiekta. FV jest w bazie - wymaga ręcznego sprawdzenia.");
        }

        decimal? net = TryReadDecimal(document, "WartoscNetto");
        // "WartoscVat", NIE "WartoscPodatku" - ten drugi atrybut nie istnieje w Sferze
        // (0 trafień w całym CHM), przez co totals.vat było zawsze null (audyt 2026-06-10).
        decimal? vat = TryReadDecimal(document, "WartoscVat");

        // Net/Vat są pomocnicze (Subiekt sam wylicza, my je tylko persystujemy w Laravel
        // dla audytu). Brak nie zatrzymuje flow - zostawiamy null.
        return new InvoiceTotalsDto(net, vat, gross);
    }

    /// <summary>[STA] Kwoty nagłówka PZ fail-soft (DocumentTotals) - jedna ścieżka dla GET /receipts/{id} i POST /receipts.</summary>
    private static DocumentAmounts ReadTotals(object dok) => DocumentTotals.Read(name => TryReadDecimal(dok, name));

    // -------------------------- Lookup --------------------------

    public Task<ProductDto?> FindProductByEanAsync(string ean, CancellationToken ct)
    {
        return RunOnStaAsync<ProductDto?>(() =>
        {
            string symbol = ean;
            if (!(bool)Session.Towary.Istnieje(symbol))
            {
                return null;
            }

            dynamic towar = Session.Towary.Wczytaj(symbol);
            try
            {
                return new ProductDto(
                    SubiektId: ToInt64(towar.Identyfikator),
                    Symbol: (string)towar.Symbol,
                    Ean: ean,
                    Name: (string)towar.Nazwa,
                    // Atrybuty wg CHM: SprzedazVatId (id/symbol z sl_StawkaVAT) i SprzedazJm/ZakupJm.
                    // Wczesniejsze "VatStawka"/"JmZakupu" nie istnialy -> zawsze 23 / "szt.".
                    VatRate: ReadTowarVatRate(towar) ?? 23m,
                    Unit: TryReadString(towar, "SprzedazJm") ?? TryReadString(towar, "ZakupJm") ?? "szt.",
                    IsActive: true);
            }
            finally
            {
                TryClose(towar);
            }
        }, ct);
    }

    /// <summary>
    /// Stawka VAT sprzedazy towaru w procentach. Towar.SprzedazVatId to id (Long) LUB symbol (String)
    /// z sl_StawkaVAT; procent jest w kolumnie vat_Stawka (money, "Procent stawki" - wg widoku
    /// vwStawkaVAT mapowany 1:1 na ob_VatProc). Null gdy nie da sie ustalic (wolajacy da domyslne 23).
    /// </summary>
    private decimal? ReadTowarVatRate(dynamic towar)
    {
        object? raw;
        try { raw = (object?)towar.SprzedazVatId; }
        catch (Exception ex) { _logger.LogWarning(ex, "Towar.SprzedazVatId nieodczytany"); return null; }
        if (raw is null) return null;

        try
        {
            using var conn = new Microsoft.Data.SqlClient.SqlConnection(SqlConnStr());
            conn.Open();
            using var cmd = conn.CreateCommand();
            if (raw is string symbol)
            {
                cmd.CommandText = "SELECT TOP 1 vat_Stawka FROM sl_StawkaVAT WHERE vat_Symbol = @s";
                cmd.Parameters.AddWithValue("@s", symbol);
            }
            else
            {
                cmd.CommandText = "SELECT TOP 1 vat_Stawka FROM sl_StawkaVAT WHERE vat_Id = @id";
                cmd.Parameters.AddWithValue("@id", Convert.ToInt32(raw));
            }
            cmd.CommandTimeout = 10;
            var result = cmd.ExecuteScalar();
            return result is null || result == DBNull.Value ? null : Convert.ToDecimal(result);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "sl_StawkaVAT lookup dla SprzedazVatId={Raw} padl", raw);
            return null;
        }
    }

    public Task<ContractorDto?> FindContractorByNipAsync(string nip, CancellationToken ct)
    {
        return RunOnStaAsync<ContractorDto?>(() =>
        {
            string symbol = nip;
            if (!(bool)Session.Kontrahenci.Istnieje(symbol))
            {
                return null;
            }

            dynamic kh = Session.Kontrahenci.Wczytaj(symbol);
            try
            {
                return new ContractorDto(
                    IsPerson: TryReadBool(kh, "Osoba") ?? false,
                    Symbol: (string)kh.Symbol,
                    Nip: TryReadString(kh, "NIP"),
                    Name: (string)kh.Nazwa,
                    FullName: TryReadString(kh, "NazwaPelna"),
                    FirstName: null,
                    LastName: null,
                    Email: TryReadString(kh, "Email"),
                    Address: new AddressDto(
                        Street: TryReadString(kh, "Ulica") ?? "",
                        PostCode: TryReadString(kh, "KodPocztowy") ?? "",
                        City: TryReadString(kh, "Miejscowosc") ?? "",
                        CountryCode: TryReadString(kh, "Kraj") ?? "PL"));
            }
            finally
            {
                TryClose(kh);
            }
        }, ct);
    }

    public Task<object?> InvokeRawAsync(string method, IReadOnlyList<object?> args, CancellationToken ct)
    {
        return RunOnStaAsync<object?>(() =>
        {
            // Dot-navigated method call: "Magazyny.Liczba" -> Session.Magazyny.Liczba(args)
            var parts = method.Split('.');
            object current = Session;
            for (int i = 0; i < parts.Length - 1; i++)
            {
                current = current.GetType().InvokeMember(parts[i],
                    BindingFlags.GetProperty | BindingFlags.Instance | BindingFlags.Public,
                    null, current, Array.Empty<object>())!;
            }

            // Argumenty z JSON przychodza jako JsonElement (System.Text.Json) - nie marshaluja sie do
            // VARIANT. Mapujemy na prymitywy wg ValueKind.
            object?[] comArgs = args.Select(ToComArgument).ToArray();
            string lastPart = parts[^1];
            object? result = current.GetType().InvokeMember(lastPart,
                BindingFlags.InvokeMethod | BindingFlags.GetProperty | BindingFlags.Instance | BindingFlags.Public,
                null, current, comArgs);

            // Wynik-RCW nie serializuje sie do JSON ({}), a bez release cieknie na STA.
            if (result is not null && Marshal.IsComObject(result))
            {
                string? ident = TryReadString(result, "Identyfikator") ?? TryReadString(result, "Nazwa");
                try { Marshal.ReleaseComObject(result); } catch { /* cleanup */ }
                return $"<COM object{(ident is null ? "" : $" {ident}")}>";
            }
            return result;
        }, ct);
    }

    private static object? ToComArgument(object? arg) => arg switch
    {
        System.Text.Json.JsonElement je => je.ValueKind switch
        {
            System.Text.Json.JsonValueKind.Number => je.TryGetInt64(out long l) ? l : je.GetDouble(),
            System.Text.Json.JsonValueKind.String => je.GetString(),
            System.Text.Json.JsonValueKind.True => true,
            System.Text.Json.JsonValueKind.False => false,
            System.Text.Json.JsonValueKind.Null or System.Text.Json.JsonValueKind.Undefined => null,
            _ => je.GetRawText(),
        },
        _ => arg,
    };

    // -------------------------- Building blocks --------------------------

    /// <summary>
    /// Find-or-create kontrahenta po Symbolu (NIP dla firm, custom dla osób).
    /// Zwraca Identyfikator kontrahenta w Subiekcie.
    /// </summary>
    private long ResolveOrCreateContractor(ContractorDto c)
    {
        // 1. Lookup po NIP (firmy) - kontrahent moze juz byc w Subiekcie z innym Symbol-em
        // (klient utworzyl recznie, lub byl zaimportowany z innego systemu). NIE
        // nadpisujemy danych - zostawiamy adres wpisany w Subiekcie.
        if (!string.IsNullOrEmpty(c.Nip))
        {
            var byNip = FindContractorIdByNip(c.Nip);
            if (byNip.HasValue)
            {
                _logger.LogInformation("Contractor matched by NIP {Nip} -> kh_Id={Id}", c.Nip, byNip.Value);
                return byNip.Value;
            }
        }

        string symbol = c.Symbol;

        // Dopiero tu (po chybionym NIP) Symbol idzie do Subiekta - za dlugi konczyl sie 0x80040E21 i 500.
        if (ContractorFields.ValidateSymbol(symbol) is { } symbolError)
        {
            throw new InvalidContractorSymbolException(symbol, symbolError);
        }

        // 2. Istnieje po Symbolu: UPDATE danych z biezacego payload (klient mogl sie przeprowadzic
        // / zmienic nazwisko - reuse symbol/Identyfikator, ale ksiegowosc oczekuje
        // aktualnych danych na FV). Update tylko gdy widoczna roznica - mniej write'ow.
        if ((bool)Session.Kontrahenci.Istnieje(symbol))
        {
            dynamic existing = Session.Kontrahenci.Wczytaj(symbol);
            try
            {
                long id = ToInt64(existing.Identyfikator);
                UpdateContractorIfChanged(existing, c);
                return id;
            }
            finally
            {
                TryClose(existing);
            }
        }

        dynamic kh = Session.Kontrahenci.Dodaj();
        try
        {
            kh.Osoba = c.IsPerson;
            kh.Symbol = symbol;
            ApplyContractorFields(kh, c);
            kh.Zapisz();
            return ToInt64(kh.Identyfikator);
        }
        finally
        {
            TryClose(kh);
        }
    }

    /// <summary>
    /// Update istniejacego kontrahenta wartosciami z DTO. Sprawdza czy cos sie
    /// zmienilo zeby uniknac niepotrzebnego Zapisz() (audit trail w Subiekcie
    /// + konflikty miedzy rownoleglymi sesjami).
    /// </summary>
    private static void UpdateContractorIfChanged(dynamic existing, ContractorDto c)
    {
        bool changed = false;
        var truncatedName = c.Name.Length > SubiektNazwaMaxLen ? c.Name[..SubiektNazwaMaxLen] : c.Name;
        changed |= TryUpdate(existing, "Nazwa", truncatedName);
        changed |= TryUpdate(existing, "NazwaPelna", c.FullName ?? c.Name);
        changed |= TryUpdate(existing, "Miejscowosc", c.Address.City);
        changed |= TryUpdate(existing, "KodPocztowy", c.Address.PostCode);
        changed |= TryUpdate(existing, "Ulica", c.Address.Street);
        if (!string.IsNullOrEmpty(c.Email))
        {
            changed |= TryUpdate(existing, "Email", c.Email);
        }
        if (!string.IsNullOrEmpty(c.Nip))
        {
            changed |= TryUpdate(existing, "NIP", c.Nip);
        }

        if (changed)
        {
            try { existing.Zapisz(); } catch { /* read-only contractor (rzadkie) - skip */ }
        }
    }

    /// <summary>
    /// Lookup kh_Id po NIP. Subiekt trzyma NIP w adr__Ewid (TypAdresu=1, glowny adres)
    /// JOIN z kh__Kontrahent. Nie ma kolumny NIP w samym kh__Kontrahent.
    /// Zwraca pierwszy match (mogą być duplikaty - klient widzi sam i konsoliduje recznie).
    /// NIP porownywany po normalizacji obu stron (ContractorFields.NormalizeNip + REPLACE w SQL) - jak filtr
    /// GET /invoices?nip=; wczesniej dosłowne '=' i kartoteka z kreskami dawala duplikat po Symbolu.
    /// Blad SQL RZUCA <see cref="ContractorLookupUnavailableException"/> (fail-closed): wczesniej null ->
    /// kontrahent zakladany po Symbolu -> duplikat, gdy kartoteke zalozono recznie z innym symbolem.
    /// </summary>
    private long? FindContractorIdByNip(string nip)
    {
        var normalized = ContractorFields.NormalizeNip(nip);
        if (normalized.Length == 0) return null;

        try
        {
            using var conn = new Microsoft.Data.SqlClient.SqlConnection(SqlConnStr());
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                SELECT TOP 1 k.kh_Id
                FROM kh__Kontrahent k
                JOIN adr__Ewid a ON a.adr_IdObiektu = k.kh_Id AND a.adr_TypAdresu = 1
                WHERE REPLACE(REPLACE(a.adr_NIP, '-', ''), ' ', '') = @nip
                ORDER BY k.kh_Id ASC";
            cmd.Parameters.AddWithValue("@nip", normalized);
            cmd.CommandTimeout = 10;
            var result = cmd.ExecuteScalar();
            return result == null || result == DBNull.Value ? null : Convert.ToInt64(result);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "FindContractorIdByNip({Nip}) failed - dokument NIE powstanie (fail-closed)", nip);
            throw new ContractorLookupUnavailableException(nip, ex);
        }
    }

    /// <summary>
    /// Wszystkie kh_Id z danym NIP (adr__Ewid, TypAdresu=1) - filtr GET /invoices?nip=. NIP porownywany po
    /// normalizacji (bez '-' i spacji po obu stronach), bo Subiekt trzyma go tak, jak wpisal operator.
    /// Porownanie dokladne (=, nie LIKE) i BEZ TOP - duplikaty NIP-u sie zdarzaja, a obciety zbior dalby
    /// po cichu niepelna liste FV. Blad SQL RZUCA (nie pusty zbior, inaczej niz FindOpenReceivableContractorIds):
    /// cichy fallback zwrocilby falszywe "brak FV".
    /// </summary>
    private IReadOnlyCollection<long> FindContractorIdsByNip(string nip)
    {
        var normalized = ContractorFields.NormalizeNip(nip);
        var ids = new List<long>();
        if (normalized.Length == 0) return ids;

        using var conn = new Microsoft.Data.SqlClient.SqlConnection(SqlConnStr());
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT DISTINCT k.kh_Id
            FROM kh__Kontrahent k
            JOIN adr__Ewid a ON a.adr_IdObiektu = k.kh_Id AND a.adr_TypAdresu = 1
            WHERE REPLACE(REPLACE(a.adr_NIP, '-', ''), ' ', '') = @nip";
        cmd.Parameters.AddWithValue("@nip", normalized);
        cmd.CommandTimeout = 10;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            ids.Add(Convert.ToInt64(r.GetValue(0)));
        }
        return ids;
    }

    /// <summary>
    /// Wyszukiwarka FV (v0.14.0): kh_Id kontrahentow pasujacych do frazy po NAZWIE (adr_Nazwa = COM .Nazwa,
    /// to samo co contractor_name) lub NIP (adr_NIP) - oba w adr__Ewid (TypAdresu=1, glowny adres; NIE ma ich
    /// w kh__Kontrahent), przez czysty SQL LIKE, BEZ COM Kontrahenci.Wczytaj. To rdzen fixu perf:
    /// zamiast resolwowac kontrahenta per wiersz otwartych naleznosci (COM, drogie, O(zbior)), pytamy bazy
    /// raz o pasujace kh_Id, a potem zawezamy OtworzKolekcje przez nzf_IdObiektu IN (...). LIKE jest
    /// parametryzowany (zero injection); wildcardy w term dzialaja jak wildcardy (akceptowalne). TOP 200 -
    /// gdyby fraza byla bardzo szeroka (np. "sp"), nie budujemy gigantycznego IN.
    /// </summary>
    private HashSet<long> FindOpenReceivableContractorIds(string term)
    {
        var ids = new HashSet<long>();
        try
        {
            using var conn = new Microsoft.Data.SqlClient.SqlConnection(SqlConnStr());
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                SELECT DISTINCT TOP 200 k.kh_Id
                FROM kh__Kontrahent k
                JOIN adr__Ewid a ON a.adr_IdObiektu = k.kh_Id AND a.adr_TypAdresu = 1
                WHERE a.adr_Nazwa LIKE @s OR a.adr_NIP LIKE @s";
            // Wildcardy LIKE neutralizowane (parametr-safe) - inaczej '%'/'_' we frazie operatora dzialaja jak
            // wzorzec (np. samo '%' -> WSZYSCY kontrahenci -> contractorScope ze 200 kh_Id zamiast literalnego matcha).
            cmd.Parameters.AddWithValue("@s", "%" + OpenReceivableFields.EscapeLikeWildcards(term) + "%");
            cmd.CommandTimeout = 10;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                ids.Add(Convert.ToInt64(r.GetValue(0)));
            }
        }
        catch (Exception ex)
        {
            // Blad SQL -> pusty zbior: petla spadnie do number-path (skan po numerze). Nie wywala listingu.
            _logger.LogWarning(ex, "FindOpenReceivableContractorIds({Term}) failed", term);
        }

        return ids;
    }

    /// <summary>Ustawia pola na nowo tworzonym kontrahencie (Symbol musi byc juz set).</summary>
    private const int SubiektNazwaMaxLen = 50;

    private static void ApplyContractorFields(dynamic kh, ContractorDto c)
    {
        kh.Nazwa = c.Name.Length > SubiektNazwaMaxLen ? c.Name[..SubiektNazwaMaxLen] : c.Name;
        kh.NazwaPelna = c.FullName ?? c.Name;

        if (!string.IsNullOrEmpty(c.Nip))
        {
            kh.NIP = c.Nip;
        }

        kh.Miejscowosc = c.Address.City;
        kh.KodPocztowy = c.Address.PostCode;
        kh.Ulica = c.Address.Street;

        if (!string.IsNullOrEmpty(c.Email))
        {
            // Atrybut Sfery to "Email" (Kontrahent_Email.htm); "AdresEMail" nie istnial - TrySet polykal.
            TrySet(kh, "Email", c.Email);
        }
    }

    /// <summary>
    /// Set property na ComObject jezeli nowa wartosc rozni sie od starej.
    /// Zwraca true gdy faktycznie ustawiono. Pomija set gdy nowa wartosc null/empty.
    /// </summary>
    private static bool TryUpdate(dynamic obj, string prop, string? newValue)
    {
        if (string.IsNullOrEmpty(newValue))
        {
            return false;
        }

        try
        {
            var current = obj.GetType().InvokeMember(prop,
                BindingFlags.GetProperty | BindingFlags.Instance | BindingFlags.Public,
                null, obj, null);
            string currentStr = current?.ToString() ?? string.Empty;
            if (string.Equals(currentStr, newValue, StringComparison.Ordinal))
            {
                return false;
            }

            obj.GetType().InvokeMember(prop,
                BindingFlags.SetProperty | BindingFlags.Instance | BindingFlags.Public,
                null, obj, new object[] { newValue });
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Buduje Uwagi dokumentu tak, by NA PEWNO zawierały external_reference - na tym
    /// opiera się anty-duplikat (<see cref="FindExistingDocumentByReference"/> szuka
    /// dok_Uwagi LIKE '%ref%' w dok__Dokument). Nie polegamy na tym, że klient sam wklei referencję
    /// do notes (kontrakt §5 obiecuje tę warstwę bezwarunkowo); doklejamy ją, jeśli
    /// jeszcze jej tam nie ma.
    /// </summary>
    // Logika w UwagiFields (testowalna; limit varchar(500) z zachowaniem ref).
    private static string BuildUwagiWithReference(string? notes, string externalReference)
        => UwagiFields.Build(notes, externalReference);

    /// <summary>
    /// Ustawia datę na dokumencie, ale TYLKO gdy klient podał datę inną niż dzisiejsza.
    /// Dla domyślnego przypadku (issue_date = dziś) nie dotykamy atrybutu - Subiekt sam
    /// wpisuje bieżącą datę, więc zachowanie produkcyjne się nie zmienia. Data wsteczna
    /// (backdating, np. fakturowanie na przełomie miesiąca) była wcześniej CICHO ignorowana
    /// i dokument dostawał datę bieżącą = zły okres VAT (audyt 2026-06-10 pkt 4). Teraz
    /// ustawiamy twardo (SetCom) - ewentualna odmowa Sfery jest widocznym błędem zamiast
    /// FV ze złą datą.
    /// </summary>
    private static void SetDocumentDateIfBackdated(dynamic document, string attribute, string? isoDate)
    {
        if (string.IsNullOrWhiteSpace(isoDate))
        {
            return;
        }

        if (!DateTime.TryParseExact(isoDate, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date))
        {
            throw new InvalidOperationException(
                $"Nieprawidłowy format daty '{isoDate}' dla atrybutu {attribute} (oczekiwane YYYY-MM-DD).");
        }

        if (date.Date == DateTime.Today)
        {
            return;
        }

        SetCom((object)document, attribute, date.Date);
    }

    /// <summary>
    /// Anty-duplikat (warstwa 2 idempotencji) po external_reference - FAIL-CLOSED (spec 2026-10-10, backlog 138; do v0.19.x
    /// catch-all zwracal null = "brak duplikatu" = dokument wystawiany mimo awarii skanu). Kandydaci z read-only SQL po
    /// dok__Dokument - WSZYSTKIE magazyny (COM OtworzKolekcje widzi tylko magazyn sesji: CHM SuDokumentyManager_OtworzKolekcje,
    /// a skan idzie przed SetSessionWarehouse - do v0.19.x dokument z innego magazynu nie byl wykrywany). Token-check, duch
    /// (dok_Status = 2) i deadline w <see cref="DuplicateScan"/>; potwierdzenie COM WczytajDokument. Rzuca
    /// DuplicateCheckUnavailableException (503 DUPLICATE_CHECK_UNAVAILABLE) albo SferaUnavailableException (503 SUBIEKT_UNAVAILABLE).
    /// [STA] - wolane z Create*Core po preflighcie sesji, PRZED pierwszym zapisem (gwarancja "nic nie zapisano").
    /// </summary>
    private ExistingDocument? FindExistingDocumentByReference(string externalReference, int dokTyp)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        return DuplicateScan.Find(
            externalReference,
            DokTyp.Name(dokTyp),
            fetchCandidates: () => FetchDuplicateCandidates(externalReference, dokTyp),
            verifyLoads: VerifyDocumentLoads,
            sessionAlive: IsSessionAlive,
            deadlineExceeded: () => sw.Elapsed > DuplicateScan.Deadline,
            logger: _logger);
    }

    // Prefiltr SQL: dok_Uwagi LIKE '%ref%' to podciag (token-check robi rdzen), bez TOP (ref "sys:order:1" jest podciagiem
    // "sys:order:1xxx" - cap moglby odciac wlasciwy, starszy dokument), strumieniowo przez SqlDataReader (iterator - rdzen
    // przerywa po pierwszym potwierdzonym trafieniu), DESC po dok_Id. Wlasny SqlConnection jak FindContractorIdByNip
    // (PolaczenieAdoNet Sfery przychodzi jako __ComObject). Kolumny ze zrzutu schematu dok__Dokument: dok_Typ int,
    // dok_Uwagi TUwagi varchar(500), dok_NrPelny TNrDok (REALNA kolumna; dok_NumerPelny to atrybut COM), dok_Status int.
    // Escapowanie nawiasowe ([%] [_] [[]) jak `search` w open-receivables - bez klauzuli ESCAPE. CommandTimeout dotyczy
    // pojedynczego Read; budzet calego skanu pilnuje Stopwatch w FindExistingDocumentByReference.
    private IEnumerable<DuplicateCandidate> FetchDuplicateCandidates(string externalReference, int dokTyp)
    {
        using var conn = new Microsoft.Data.SqlClient.SqlConnection(SqlConnStr());
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT dok_Id, dok_NrPelny, dok_Uwagi, dok_Status FROM dok__Dokument "
                        + "WHERE dok_Typ = @typ AND dok_Uwagi LIKE @pat ORDER BY dok_Id DESC";
        cmd.CommandTimeout = 10;
        cmd.Parameters.AddWithValue("@typ", dokTyp);
        cmd.Parameters.AddWithValue("@pat", "%" + OpenReceivableFields.EscapeLikeWildcards(externalReference) + "%");
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            yield return new DuplicateCandidate(
                Convert.ToInt64(r["dok_Id"]),
                r["dok_NrPelny"] as string ?? "",
                r["dok_Uwagi"] as string ?? "",
                Convert.ToInt32(r["dok_Status"]));
        }
    }

    // [STA] Potwierdzenie COM: WczytajDokument zwraca obiekt = dokument istnieje (dla uniewaznionych, status 2, rdzen nie pyta).
    // Wyjatek propaguje do rdzenia, ktory sonduje sesje: martwa -> SferaUnavailable, zywa -> DuplicateCheckUnavailable
    // (nie zgadujemy "ducha" po wyjatku - r1 F2). Uchwyt zwalniany w finally (TryClose = Zamknij + release).
    private bool VerifyDocumentLoads(long documentId)
    {
        dynamic? dok = null;
        try
        {
            dok = Session.SuDokumentyManager.WczytajDokument(documentId);
            return dok is not null;
        }
        finally
        {
            if (dok is not null) TryClose(dok);
        }
    }

    private void AddLineToDocument(dynamic document, string? ean, string name, decimal quantity, string unit, decimal unitPriceGross, int? warehouseId = null, bool useNetPrice = false, decimal vatRate = 23m, decimal? unitPriceNet = null)
    {
        dynamic position;
        bool isTowar = false;

        if (!string.IsNullOrEmpty(ean))
        {
            // EAN podany - MUSI istnieć w Subiekcie. Cichy fallback do "usługi jednorazowej"
            // maskowałby brak synchronizacji towaru: FS/PZ by się wystawił, ale magazyn
            // by się nie ruszył dla tej pozycji - rozjazd księgowy.
            if (!(bool)Session.Towary.Istnieje(ean))
            {
                throw new MissingProductException(ean);
            }

            dynamic towar = Session.Towary.Wczytaj(ean);
            try
            {
                position = document.Pozycje.Dodaj(towar);
                isTowar = true;
            }
            finally
            {
                TryClose(towar);
            }
        }
        else
        {
            // EAN pusty/null - świadomie "usługa jednorazowa" (np. wysyłka, korekta
            // kwotowa zwrotu pieniężnego z InvoiceCorrectionIssuer).
            position = document.Pozycje.DodajUslugeJednorazowa();
            position.UslJednNazwa = name;
        }

        // SuPozycja.MagazynId - magazyn z ktorego towar wychodzi (dla FS) lub do ktorego
        // wchodzi (dla PZ). Ustawiamy tylko dla towarow (nie dla uslug jednorazowych
        // ktore nie maja stanu magazynowego).
        if (isTowar && warehouseId.HasValue)
        {
            TrySet(position, "MagazynId", warehouseId.Value);
        }

        position.IloscJm = ToComQuantity(quantity);
        position.Jm = string.IsNullOrEmpty(unit) ? "szt." : unit;

        if (useNetPrice)
        {
            // PZ liczy od cen NETTO (LiczonyOdCenBrutto=true rzuca 0x80004005 na Zapisz()
            // dla PZ - sprawdzone empirycznie + istniejace PZ klienta maja ob_CenaNetto
            // ustawione, ob_CenaBrutto wyliczone z VatProc).
            // Gdy klient podal unit_price_net wprost - uzywamy go bez przeliczania
            // (eliminuje groszowe rozjazdy zaokraglen przy cenach zakupu). W przeciwnym
            // razie przeliczamy brutto -> netto po VAT-cie z LineDto.
            decimal netPrice = unitPriceNet ?? (unitPriceGross / (1m + (vatRate / 100m)));
            position.CenaNettoPrzedRabatem = (double)netPrice;
        }
        else
        {
            position.CenaBruttoPrzedRabatem = (double)unitPriceGross;
        }
    }

    private void AddShippingLineToDocument(dynamic document, ShippingDto shipping)
    {
        dynamic position = document.Pozycje.DodajUslugeJednorazowa();
        position.UslJednNazwa = shipping.Name;
        position.IloscJm = 1;
        position.Jm = "szt.";
        position.CenaBruttoPrzedRabatem = (double)shipping.UnitPriceGross;
    }

    /// <summary>
    /// Po NaPodstawie() KFS ma skopiowane pozycje z FS - znajdujemy pozycję po Towar.Identyfikator
    /// (numeric tw_Id, stabilny match) i ustawiamy IloscJmPoKorekcie. Pozycje nieobjęte korektą
    /// zostają z defaultem. Zwraca true gdy match znaleziony.
    ///
    /// Strategie matchowania (kolejność):
    /// 1. EAN → tw_Id przez Towary.Wczytaj(ean), porównanie z poz.TowarId
    /// 2. Sequential: jeśli pozCount == 1 i to jedyny call dla tego KFS - bierz pozycję 1
    ///    (1:1 mapping w przypadkach single-item refund)
    /// </summary>
    private bool TryAdjustExistingPosition(dynamic document, string ean, decimal deltaQuantity, HashSet<int> usedPositions)
    {
        int pozCount;
        try { pozCount = (int)document.Pozycje.Liczba; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "TryAdjustExistingPosition: nie moge odczytac Pozycje.Liczba");
            return false;
        }

        // Pre-resolve EAN -> tw_Id przez Session.Towary.Wczytaj.
        long? targetTowarId = null;
        try
        {
            if ((bool)Session.Towary.Istnieje(ean))
            {
                dynamic towar = Session.Towary.Wczytaj(ean);
                try { targetTowarId = ToInt64(towar.Identyfikator); }
                finally { TryClose(towar); }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "TryAdjustExistingPosition: nie udalo sie zresolvowac EAN={Ean} -> tw_Id", ean);
        }

        _logger.LogInformation(
            "TryAdjustExistingPosition: szukam ean={Ean} (tw_Id={TwId}), delta={Delta}, pozCount={Count}",
            ean, targetTowarId?.ToString() ?? "<unresolved>", deltaQuantity, pozCount);

        // Sfera Pozycje.Element jest 1-indexed (COM Automation standard).
        for (int i = 1; i <= pozCount; i++)
        {
            dynamic? poz = null;
            try
            {
                try { poz = document.Pozycje.Element(i); }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "TryAdjustExistingPosition: Element({I}) rzucil", i);
                    continue;
                }
                if (poz == null) continue;
                if (usedPositions.Contains(i)) continue;

                // Diagnostyka: jakie property faktycznie sa dostepne na pozycji KFS po NaPodstawie.
                long? posTowarId = TryReadInt64(poz, "TowarId");
                long? posIdentyfikator = TryReadInt64(poz, "Identyfikator");
                decimal posIloscJm = -1m;
                try { posIloscJm = Convert.ToDecimal(poz.IloscJm); } catch { /* ignore */ }

                long? posTowarIdFromTowar = null;
                string? posSymbol = null, posEan = null;
                try
                {
                    dynamic towar = poz.Towar;
                    if (towar != null)
                    {
                        posTowarIdFromTowar = TryReadInt64(towar, "Identyfikator");
                        posSymbol = TryReadString(towar, "Symbol");
                        posEan = TryReadString(towar, "EAN");
                    }
                }
                catch { /* ignore - poz moze nie miec Towar (uslugowa) */ }

                _logger.LogInformation(
                    "  poz[{I}]: TowarId={TowarId}, Identyfikator={Ident}, Towar.Identyfikator={TI}, " +
                    "Towar.Symbol={Symbol}, Towar.EAN={Ean}, IloscJm={Qty}",
                    i,
                    posTowarId?.ToString() ?? "<null>",
                    posIdentyfikator?.ToString() ?? "<null>",
                    posTowarIdFromTowar?.ToString() ?? "<null>",
                    posSymbol ?? "<null>",
                    posEan ?? "<null>",
                    posIloscJm);

                // Match priority: TowarId via dispatch -> Towar.Identyfikator -> Symbol/EAN string
                bool match = false;
                if (targetTowarId.HasValue)
                {
                    match = posTowarId == targetTowarId
                         || posTowarIdFromTowar == targetTowarId;
                }
                if (!match)
                {
                    match = string.Equals(posSymbol, ean, StringComparison.OrdinalIgnoreCase)
                         || string.Equals(posEan, ean, StringComparison.OrdinalIgnoreCase);
                }

                if (!match) continue;

                decimal newQty = posIloscJm >= 0 ? posIloscJm + deltaQuantity : 0m;
                if (newQty < 0)
                {
                    // Zwrot wiekszy niz ilosc na pozycji - wczesniej cicho zerowane (KFS zanizony).
                    throw new InvalidCorrectionException(
                        $"Korekta ean={ean}: quantity={deltaQuantity} przekracza ilosc na pozycji FS ({posIloscJm}).");
                }

                try
                {
                    SetComProperty(poz, "IloscJmPoKorekcie", ToComQuantity(newQty));
                    _logger.LogInformation("  poz[{I}]: IloscJmPoKorekcie ustawione na {NewQty}", i, newQty);
                    usedPositions.Add(i);
                    return true;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "TryAdjustExistingPosition: SetProperty IloscJmPoKorekcie={NewQty} padlo", newQty);
                    return false;
                }
            }
            finally
            {
                // Pozycja KFS NIE jest dokumentem - nie ma Zamknij(), tylko zwalniamy COM RCW.
                if (poz != null)
                {
                    try { Marshal.ReleaseComObject((object)poz); } catch { /* RCW already released */ }
                }
            }
        }
        return false;
    }

    /// <summary>
    /// Korekta pozycji uslugi jednorazowej (np. zwrot wysylki w pelnym zwrocie zamowienia).
    /// FS dodaje wysylke przez Pozycje.DodajUslugeJednorazowa(), w KFS po NaPodstawie() ta
    /// pozycja jest skopiowana z UslugaJednorazowa==true. Nie ma Towar.Identyfikator/EAN,
    /// wiec match po nameHint (case-insensitive). Bez hinta - bierzemy jedyna pozycje
    /// uslugowa; jesli jest ich >1, zwracamy false (operator musi wystawic KFS recznie).
    ///
    /// QuantityChange jest ujemne (np. -1 zwraca 1 szt). Wynikowe IloscJmPoKorekcie =
    /// max(currentQty + change, 0).
    /// </summary>
    private bool TryAdjustServicePosition(dynamic document, string? nameHint, decimal quantityChange, HashSet<int> usedPositions)
    {
        int pozCount;
        try { pozCount = (int)document.Pozycje.Liczba; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "TryAdjustServicePosition: nie moge odczytac Pozycje.Liczba");
            return false;
        }

        _logger.LogInformation(
            "TryAdjustServicePosition: szukam uslugi jednorazowej, nameHint='{NameHint}', delta={Delta}, pozCount={Count}",
            nameHint ?? "<null>", quantityChange, pozCount);

        // Faza 1: zbierz wszystkie pozycje uslugowe + ich nazwy. RCW pozostawiamy otwarte do
        // konca metody bo bedziemy potencjalnie ustawiac IloscJmPoKorekcie na trafionej pozycji.
        var serviceMatches = new List<(int Index, dynamic Position, string? UslJednNazwa, decimal IloscJm)>();
        for (int i = 1; i <= pozCount; i++)
        {
            dynamic? poz = null;
            try { poz = document.Pozycje.Element(i); }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "TryAdjustServicePosition: Element({I}) rzucil", i);
                continue;
            }
            if (poz == null) continue;

            bool isUsluga = false;
            try { isUsluga = (bool)poz.UslugaJednorazowa; } catch { /* atrybut moze brakowac */ }
            if (!isUsluga || usedPositions.Contains(i))
            {
                // Zuzyta przez wczesniejsza linie korekty (dwie uslugi o tej samej nazwie - dwie pozycje).
                try { Marshal.ReleaseComObject((object)poz); } catch { /* ignore */ }
                continue;
            }

            string? uslName = TryReadString(poz, "UslJednNazwa");
            decimal iloscJm = -1m;
            try { iloscJm = Convert.ToDecimal(poz.IloscJm); } catch { /* ignore */ }

            _logger.LogInformation(
                "  poz[{I}] (usluga): UslJednNazwa='{Name}', IloscJm={Qty}", i, uslName ?? "<null>", iloscJm);

            serviceMatches.Add((i, poz, uslName, iloscJm));
        }

        try
        {
            if (serviceMatches.Count == 0)
            {
                _logger.LogWarning("TryAdjustServicePosition: brak pozycji uslugowych w KFS");
                return false;
            }

            // Match priority: dokladne (case-insensitive, trim) > prefix > pojedyncza pozycja.
            (int Index, dynamic Position, string? UslJednNazwa, decimal IloscJm)? chosen = null;

            if (!string.IsNullOrWhiteSpace(nameHint))
            {
                string hint = nameHint.Trim();
                chosen = serviceMatches.FirstOrDefault(m =>
                    !string.IsNullOrEmpty(m.UslJednNazwa) &&
                    string.Equals(m.UslJednNazwa.Trim(), hint, StringComparison.OrdinalIgnoreCase));

                if (chosen.HasValue && chosen.Value.Position == null)
                {
                    chosen = null;
                }

                if (!chosen.HasValue)
                {
                    chosen = serviceMatches.FirstOrDefault(m =>
                        !string.IsNullOrEmpty(m.UslJednNazwa) &&
                        m.UslJednNazwa.IndexOf(hint, StringComparison.OrdinalIgnoreCase) >= 0);

                    if (chosen.HasValue && chosen.Value.Position == null)
                    {
                        chosen = null;
                    }
                }
            }

            if (!chosen.HasValue && serviceMatches.Count == 1)
            {
                chosen = serviceMatches[0];
            }

            if (!chosen.HasValue)
            {
                _logger.LogWarning(
                    "TryAdjustServicePosition: nameHint='{Hint}' nie pasuje do zadnej z {Count} pozycji uslugowych",
                    nameHint ?? "<null>", serviceMatches.Count);
                return false;
            }

            var target = chosen.Value;
            decimal newQty = target.IloscJm >= 0 ? target.IloscJm + quantityChange : 0m;
            if (newQty < 0)
            {
                throw new InvalidCorrectionException(
                    $"Korekta uslugi '{target.UslJednNazwa}': quantity={quantityChange} przekracza ilosc na pozycji FS ({target.IloscJm}).");
            }

            try
            {
                SetComProperty(target.Position, "IloscJmPoKorekcie", ToComQuantity(newQty));
                _logger.LogInformation(
                    "  poz[{I}] (usluga '{Name}'): IloscJmPoKorekcie ustawione na {NewQty}",
                    target.Index, target.UslJednNazwa ?? "<null>", newQty);
                usedPositions.Add(target.Index);
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "TryAdjustServicePosition: SetProperty IloscJmPoKorekcie={NewQty} padlo", newQty);
                return false;
            }
        }
        finally
        {
            foreach (var match in serviceMatches)
            {
                if (match.Position != null)
                {
                    try { Marshal.ReleaseComObject((object)match.Position); } catch { /* RCW already released */ }
                }
            }
        }
    }

    /// <summary>Jak TryReadInt64, ale wyjatek odczytu PROPAGUJE (dla sciezek fail-closed); null/DBNull -> null.</summary>
    private static long? ReadInt64OrNull(object target, string propName)
    {
        object? raw = target.GetType().InvokeMember(propName,
            BindingFlags.GetProperty | BindingFlags.Instance | BindingFlags.Public,
            null, target, Array.Empty<object>());
        return raw is null || raw is DBNull ? null : Convert.ToInt64(raw);
    }

    /// <summary>Czy wiersz nz__Finanse o tym id ma podany nzf_Typ (19=BP, 20=BW, 39=naleznosc, 40=zobowiazanie) - filtr po kolumnie DB.
    /// Awaria odczytu = ScanFailed (502, ponawialne: oba wywolania sa PRZED zapisem), nigdy "brak wiersza".</summary>
    private bool HasFinanceRow(long nzfId, int nzfTyp)
    {
        dynamic? col = null;
        try
        {
            col = Session.FinManager.OtworzKolekcje($"nzf_Id={nzfId} AND nzf_Typ={nzfTyp}", "");
            return Convert.ToInt32(col.Liczba) > 0;
        }
        catch (Exception ex)
        {
            throw new SettlementException(SettlementError.ScanFailed,
                $"Nie mozna odczytac typu wiersza nz__Finanse {nzfId} - przerwano przed zapisem, ponow pozniej.", ex);
        }
        finally
        {
            if (col is not null) { try { Marshal.ReleaseComObject(col); } catch { /* cleanup */ } }
        }
    }

    private static long? TryReadInt64(object target, string propName)
    {
        try
        {
            object? raw = target.GetType().InvokeMember(propName,
                BindingFlags.GetProperty | BindingFlags.Instance | BindingFlags.Public,
                null, target, Array.Empty<object>());
            return raw is null ? null : Convert.ToInt64(raw);
        }
        catch { return null; }
    }

    private void ApplyPayment(dynamic document, PaymentDto payment)
    {
        // Sfera nie ma *Id dla wszystkich form: PlatnoscGotowka i PlatnoscPrzelew mają tylko Kwota.
        // PlatnoscKredyt/PlatnoscKarta/PlatnoscRaty/PlatnoscKredyt mają *Id (słowniki sl_FormaPlatnosci itd.).
        // SetCom (NIE TrySet) gwarantuje że literówka w atrybucie da 500 zamiast cicho zapisać FV bez formy.
        if (payment.MethodSubiektId.HasValue)
        {
            SetCom(document, payment.Attribute + "Id", payment.MethodSubiektId.Value);
        }
        SetCom(document, payment.Attribute + "Kwota", (double)payment.Amount);
    }

    /// <summary>
    /// Wariant ApplyPayment dla KFS. Po NaPodstawie() Sfera defaultowo wpisuje
    /// PlatnoscGotowkaKwota = abs(wartosc KFS). Jesli klient zaplacil przelewem/karta,
    /// trzeba najpierw wyzerowac gotowke (zeby nie sumowac dwoch form), a potem ustawic
    /// docelowa forme.
    ///
    /// Kwota: amount jest pozytywna (np. 48.48) i reprezentuje wartosc zwrotu do klienta.
    /// Subiekt traktuje to jako "do zwrotu danym sposobem".
    /// </summary>
    private void ApplyCorrectionPayment(dynamic document, PaymentDto payment)
    {
        // 1. Wyzeruj domyslna gotowke (chyba ze targetem jest gotowka).
        if (!string.Equals(payment.Attribute, "PlatnoscGotowka", StringComparison.Ordinal))
        {
            try
            {
                SetCom(document, "PlatnoscGotowkaKwota", 0.0);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "ApplyCorrectionPayment: nie udalo sie wyzerowac PlatnoscGotowkaKwota");
            }
        }

        // 2. Ustaw forme docelowa - identycznie jak FS (Id + Kwota).
        ApplyPayment(document, payment);
    }

    /// <summary>
    /// Ustawia property na obiekcie COM przez reflection. Wyjątek propaguje
    /// (w przeciwieństwie do <see cref="TrySet"/> które połyka błąd).
    /// Używaj dla pól krytycznych biznesowo (np. forma płatności).
    /// </summary>
    private static void SetCom(object target, string propName, object value)
    {
        target.GetType().InvokeMember(propName,
            BindingFlags.SetProperty | BindingFlags.Instance | BindingFlags.Public,
            null, target, new[] { value });
    }

    /// <summary>
    /// Drukuje dokument do PDF i zwraca base64. Null gdy generowanie się nie powiedzie -
    /// FV jest już wystawiona, PDF dorabiamy później przez retry/manual.
    /// </summary>
    private string? TryGeneratePdf(dynamic document, long subiektId)
    {
        string tempPath = Path.Combine(Path.GetTempPath(), $"sub_{subiektId}_{Guid.NewGuid():N}.pdf");
        try
        {
            // 0 = gtaTypPlikuPDF (z SubiektDokumentEnum: pierwszy enum value to PDF)
            if (_options.PdfTemplateId.HasValue)
            {
                document.DrukujDoPlikuWgWzorca(_options.PdfTemplateId.Value, tempPath, 0);
            }
            else
            {
                document.DrukujDoPliku(tempPath, 0);
            }

            byte[] bytes = File.ReadAllBytes(tempPath);
            return Convert.ToBase64String(bytes);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "PDF generation failed for subiekt_id={SubiektId}, FV jest wystawiona ale bez PDF",
                subiektId);
            return null;
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { /* ignore */ }
        }
    }

    // -------------------------- Helpers (reflection na COM IDispatch) --------------------------

    private static long ToInt64(dynamic value)
    {
        // Sfera Identyfikator: czasem int, czasem long w zależności od wersji Subiekta.
        return value switch
        {
            int i => i,
            long l => l,
            _ => Convert.ToInt64(value),
        };
    }

    private static void TrySet(object target, string propName, object value)
    {
        try
        {
            target.GetType().InvokeMember(propName,
                BindingFlags.SetProperty | BindingFlags.Instance | BindingFlags.Public,
                null, target, new[] { value });
        }
        catch (Exception)
        {
            // Property może nie istnieć w tej wersji Subiekta - silently skip.
        }
    }

    /// <summary>
    /// Ustawia magazyn roboczy sesji (Subiekt.MagazynId) na czas wystawiania dokumentu i zwraca
    /// poprzednią wartość do przywrócenia. Subiekt bierze dok_MagId z magazynu SESJI, NIE z
    /// SuPozycja.MagazynId - ustawienie per-pozycja nie zmienia magazynu dokumentu na
    /// jednomagazynowej sesji (sprawdzone empirycznie 2026-06-06: dok lądował na Głównym mimo
    /// SuPozycja.MagazynId=N). Twardy set (NIE silently jak TrySet) - lepiej nie wystawić niż
    /// wystawić na zły magazyn.
    /// </summary>
    private int? SetSessionWarehouse(int? warehouseId)
    {
        if (!warehouseId.HasValue)
        {
            return null;
        }

        // Odczyt poprzedniego magazynu MUSI się udać zanim cokolwiek przestawimy - bez
        // znanej wartości nie dałoby się go przywrócić i przestawiony magazyn wyciekałby
        // na kolejne dokumenty wystawiane bez warehouse_subiekt_id (audyt 2026-06-10 pkt 8;
        // wcześniej catch ustawiał previous=0 i restore był po cichu pomijany).
        int previous;
        try
        {
            previous = Convert.ToInt32(Session.MagazynId);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                "Nie udało się odczytać bieżącego magazynu sesji (Subiekt.MagazynId) - " +
                "przerwano PRZED przestawieniem magazynu, bo bez znanej poprzedniej wartości " +
                $"nie dałoby się go przywrócić po wystawieniu dokumentu. {ex.Message}", ex);
        }

        if (previous == warehouseId.Value)
        {
            return null; // magazyn już właściwy - nic do przestawiania ani przywracania
        }

        try
        {
            Session.MagazynId = warehouseId.Value;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"Nie udało się ustawić magazynu sesji na {warehouseId.Value} - operator " +
                $"'{_options.Operator}' może nie mieć dostępu do tego magazynu w Subiekcie. {ex.Message}", ex);
        }

        return previous;
    }

    /// <summary>Przywraca magazyn roboczy sesji (best-effort), by nie wyciekał na kolejne dokumenty/KFS.</summary>
    private void RestoreSessionWarehouse(int? previous)
    {
        if (!previous.HasValue)
        {
            return;
        }

        try
        {
            Session.MagazynId = previous.Value;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Nie udało się przywrócić magazynu sesji do {Mag}", previous.Value);
        }
    }

    /// <summary>
    /// Ilość do COM: całkowita jako int (VT_I4 - dokładnie to, co most wysyłał przed v0.17.0, gdy DTO miało
    /// int), ułamkowa jako double (VT_R8, konwencja mostu dla liczb do Sfery - jak kwoty).
    /// </summary>
    private static object ToComQuantity(decimal quantity) =>
        decimal.IsInteger(quantity) && quantity is >= int.MinValue and <= int.MaxValue
            ? (int)quantity
            : (double)quantity;

    private static void SetComProperty(object target, string propName, object value)
    {
        target.GetType().InvokeMember(propName,
            BindingFlags.SetProperty | BindingFlags.Instance | BindingFlags.Public,
            null, target, new[] { value });
    }

    private static decimal? TryReadDecimal(object target, string propName)
    {
        try
        {
            object? raw = target.GetType().InvokeMember(propName,
                BindingFlags.GetProperty | BindingFlags.Instance | BindingFlags.Public,
                null, target, Array.Empty<object>());
            return raw is null ? null : Convert.ToDecimal(raw);
        }
        catch { return null; }
    }

    private static bool? TryReadBool(object target, string propName)
    {
        try
        {
            object? raw = target.GetType().InvokeMember(propName,
                BindingFlags.GetProperty | BindingFlags.Instance | BindingFlags.Public,
                null, target, Array.Empty<object>());
            return raw is null ? null : Convert.ToBoolean(raw);
        }
        catch { return null; }
    }

    private static string? TryReadString(object target, string propName)
    {
        try
        {
            object? raw = target.GetType().InvokeMember(propName,
                BindingFlags.GetProperty | BindingFlags.Instance | BindingFlags.Public,
                null, target, Array.Empty<object>());
            return raw?.ToString();
        }
        catch { return null; }
    }

    /// <summary>Czyta atrybut DateTime i formatuje YYYY-MM-DD; null gdy brak/nieustawiony (rok <= 1900).</summary>
    private static string? TryReadDateString(object target, string propName)
    {
        try
        {
            object? val = target.GetType().InvokeMember(propName,
                System.Reflection.BindingFlags.GetProperty, null, target, null);
            return val is DateTime dt && dt.Year > 1900
                ? dt.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)
                : null;
        }
        catch { return null; }
    }

    private int _consecutiveCloseFailures = 0;
    private const int CloseFailureThreshold = 3;

    private void TryClose(dynamic obj)
    {
        if (obj is null)
        {
            return;
        }

        bool zamknijFailed = false;

        try
        {
            obj.Zamknij();
            _consecutiveCloseFailures = 0;
        }
        catch (Exception ex)
        {
            zamknijFailed = true;
            _consecutiveCloseFailures++;
            _logger.LogWarning(ex,
                "Sfera Zamknij() rzucił ({Count}/{Threshold}). Sesja może być w nieczystym stanie.",
                _consecutiveCloseFailures, CloseFailureThreshold);
        }

        try { Marshal.ReleaseComObject(obj); } catch { /* COM RCW already released - bezpieczne */ }

        // Po N pod rząd nieudanych Zamknij() resetujemy sesję - kolejny dokument w skażonej
        // sesji mógłby dziedziczyć stan poprzedniego (udokumentowane jako nieprzewidywalne
        // zachowanie Sfery).
        if (zamknijFailed && _consecutiveCloseFailures >= CloseFailureThreshold)
        {
            _logger.LogError(
                "{Threshold} consecutive Zamknij() failures - resetuję sesję Sfery.",
                CloseFailureThreshold);
            ResetSessionOnSta();
            _consecutiveCloseFailures = 0;
        }
    }

    /// <summary>
    /// Resetuje sesję. WAŻNE: musi być wywołane na STA threadzie (z STA worker loop'a).
    /// Bezpośrednie wywołanie z innego threada zrobiłoby Marshal.ReleaseComObject z MTA
    /// = potencjalny race / wyjątek.
    /// </summary>
    /// <summary>
    /// [STA] Sonda: czy sesja Sfery zyje. Wolana PO wyjatku z WczytajDokument/Istnieje, zeby odroznic "dokument
    /// nie istnieje" (sesja OK -> 404/422) od "sesja padla" (operator zamknal Subiekta, RPC disconnected -> 5xx,
    /// retry). Martwa sesja jest resetowana (kolejne wywolanie otworzy ja od nowa).
    /// </summary>
    private bool IsSessionAlive()
    {
        // Sonda NIGDY nie otwiera sesji: gdy _subiekt jest null, to OpenSession() padlo w wolajacym -
        // druga proba "Uruchom" moglaby przejsc i zamaskowac pad jako "dokument nie istnieje".
        if (_subiekt is null) return false;
        dynamic? probe = null;
        try
        {
            // Aplikacja.Wersja to in-proc COM bez rundy do SQL - przy padnietym MSSQL mowilaby "zyje".
            // Pusta kolekcja po dok_Id=-1 wymaga zapytania do bazy: wyjatek = sesja/baza martwa.
            probe = _subiekt.SuDokumentyManager.OtworzKolekcje("dok_Id=-1", "");
            _ = Convert.ToInt32(probe.Liczba);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Sonda sesji Sfery padla - resetuje sesje");
            _lastError = $"{ex.GetType().Name}: {ex.Message}";
            ResetSessionOnSta();
            return false;
        }
        finally
        {
            if (probe is not null) { try { Marshal.ReleaseComObject(probe); } catch { /* cleanup */ } }
        }
    }

    private void ResetSessionOnSta()
    {
        try { _subiekt?.Zakoncz(); } catch { }
        try { if (_subiekt is not null) Marshal.ReleaseComObject(_subiekt); } catch { }
        _subiekt = null;
    }

    public ValueTask DisposeAsync()
    {
        if (_disposed) return ValueTask.CompletedTask;
        _disposed = true;

        // Sygnalizuj STA workerowi że ma się zamknąć.
        // ResetSessionOnSta() wykona się jako ostatnia akcja w workerze.
        _workQueue.CompleteAdding();

        // Czekamy max 5 sekund na zamknięcie sesji Sfery. Gdy worker wciaz pracuje (dlugi job:
        // PDF/KSeF), NIE zwalniamy kolejki - watek jest background, a Dispose pod pracujacym
        // GetConsumingEnumerable konczyl sie ObjectDisposedException na STA.
        if (!_staThread.Join(TimeSpan.FromSeconds(5)))
        {
            _logger.LogWarning("Sfera STA worker did not exit cleanly within 5s - kolejka pozostawiona workerowi");
            return ValueTask.CompletedTask;
        }

        _workQueue.Dispose();
        return ValueTask.CompletedTask;
    }
}
