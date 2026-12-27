using SubiektBridge.Api.Models;

namespace SubiektBridge.Api.Sfera;

/// <summary>
/// Abstrakcja nad sesją Sfery. Implementacje:
/// - <see cref="RealSferaSession"/> - prawdziwa sesja COM, tylko Windows.
/// - <see cref="FakeSferaSession"/> - mock dla dev (macOS/Linux) i testów.
///
/// Wszystkie operacje gwarantowane single-threaded przez <c>SferaWorker</c>
/// (nie wołać bezpośrednio z innego wątku niż dedykowany STA worker).
/// </summary>
public interface ISferaSession : IAsyncDisposable
{
    /// <summary>Wystaw fakturę sprzedaży (FS) i zwróć jej dane.</summary>
    Task<InvoiceResponseDto> CreateInvoiceAsync(InvoiceRequestDto request, CancellationToken ct);

    /// <summary>Wystaw fakturę korygującą (KFS) do istniejącej FV.</summary>
    Task<InvoiceResponseDto> CreateCorrectionAsync(
        long sourceSubiektId,
        InvoiceCorrectionRequestDto request,
        CancellationToken ct);

    /// <summary>
    /// Wystaw PZ - Przyjęcie Zewnętrzne. Dodaje towar na magazyn z ceną zakupu (dropshipping).
    /// </summary>
    Task<InvoiceResponseDto> CreateReceiptAsync(ReceiptIssueRequestDto request, CancellationToken ct);

    /// <summary>
    /// Wystaw MM - Przesunięcie Międzymagazynowe. Przenosi stan towaru między magazynami
    /// (source -> dest). Dokument wewnętrzny magazynowy, NIE idzie do KSeF.
    /// </summary>
    Task<TransferResponseDto> CreateTransferAsync(TransferRequestDto request, CancellationToken ct);

    /// <summary>Znajdź towar po EAN. Zwraca null gdy nie istnieje.</summary>
    Task<ProductDto?> FindProductByEanAsync(string ean, CancellationToken ct);

    /// <summary>Znajdź kontrahenta po NIP. Zwraca null gdy nie istnieje.</summary>
    Task<ContractorDto?> FindContractorByNipAsync(string nip, CancellationToken ct);

    /// <summary>
    /// Pobierz listę istniejących FV/KFS z Subiekta (read-only, do dopasowania do
    /// zamówień zafakturowanych przez inny system).
    /// </summary>
    Task<IReadOnlyList<InvoiceQueryItemDto>> QueryInvoicesAsync(InvoiceQueryRequestDto request, CancellationToken ct);

    /// <summary>Pobierz metadata pojedynczej FV po Subiekt ID. Null gdy nie istnieje.</summary>
    Task<InvoiceQueryItemDto?> FindInvoiceByIdAsync(long subiektId, CancellationToken ct);

    /// <summary>
    /// Rewizje FS/KFS (v0.21.2): dok_Id → "f1:…" (null dla typu spoza FS/KFS; id bez wiersza w SQL nieobecne). Read-only SQL POZA STA,
    /// liczone przez <see cref="InvoiceRevision.ComputeAll"/>. Rzuca przy awarii SQL - fail-soft (revision=null) robi kontroler.
    /// </summary>
    Task<IReadOnlyDictionary<long, string?>> GetInvoiceRevisionsAsync(IReadOnlyCollection<long> subiektIds, CancellationToken ct);

    /// <summary>
    /// Szczegóły PZ (v0.21.0): nagłówek, pozycje read-only, powiązania, fakty edytowalności, revision. Null = dokument POZYTYWNIE
    /// nie istnieje (Dokumenty.Istnieje == false). Rzuca ReceiptEditException(ReadFailed) gdy odczyt padł przy żywej sesji.
    /// </summary>
    Task<ReceiptDetailDto?> GetReceiptDetailAsync(long subiektId, CancellationToken ct);

    /// <summary>
    /// PATCH nagłówka PZ: NumerOryginalny (znormalizowany, ≤ 30 zn.). Ta sama wartość = 200 bez zapisu. Odpowiedź = stan po odczycie
    /// kontrolnym po Zapisz. Rzuca ReceiptEditException (404/409/422/500/502 wg Reason), SferaUnavailableException (503).
    /// </summary>
    Task<ReceiptDetailDto> UpdateReceiptHeaderAsync(long subiektId, string originalNumber, string? expectedRevision, CancellationToken ct);

    /// <summary>
    /// Lista otwartych naleznosci (rozrachunki sprzedazy nzf_Typ=39 z WartoscBiezaca&gt;0) w oknie kwoty
    /// - kandydaci do dopasowania z przychodzacym przelewem. Read-only, przez COM (FinManager.OtworzKolekcje
    /// + atrybuty FinDokument), NIE raw SQL. Most NIE matchuje - zwraca okno, dopasowanie robi klient.
    /// </summary>
    Task<IReadOnlyList<OpenReceivableDto>> QueryOpenReceivablesAsync(
        OpenReceivablesQueryRequestDto request,
        CancellationToken ct);

    // Otwarte ZOBOWIAZANIA (rozrachunki zakupu nzf_Typ=40, FZ) - kandydaci do dopasowania z WYPLATA.
    // Lustro QueryOpenReceivablesAsync; ten sam request/DTO (rozni je tylko nzf_Typ po stronie Sfery).
    Task<IReadOnlyList<OpenReceivableDto>> QueryOpenPayablesAsync(
        OpenReceivablesQueryRequestDto request,
        CancellationToken ct);

    /// <summary>Wygeneruj PDF pojedynczej FV (retroaktywnie). Null gdy nie istnieje lub generowanie padło.</summary>
    Task<byte[]?> GetInvoicePdfAsync(long subiektId, CancellationToken ct);

    /// <summary>Health: zwraca wersję Subiekta + status sesji.</summary>
    Task<SferaHealthDto> HealthAsync(CancellationToken ct);

    /// <summary>
    /// Wykonaj read-only SQL query na bazie Subiekta przez Subiekt.Baza.PolaczenieAdoNet.
    /// Tylko SELECT/WITH (whitelist po stronie controllera). Hard cap maxRows=1000.
    /// </summary>
    Task<QueryResultDto> QueryAsync(string sql, int maxRows, CancellationToken ct);

    /// <summary>Escape hatch - generic call do dowolnej metody Sfery (whitelist w configu).</summary>
    Task<object?> InvokeRawAsync(string method, IReadOnlyList<object?> args, CancellationToken ct);

    /// <summary>
    /// Rozlicz rozrachunek dokumentu {documentSubiektId} z istniejącą operacją bankową
    /// (zaimportowanym z wyciągu przelewem). FS/RS z wpłatą BP, FZ/KFS z wypłatą BW (<see cref="SettlementRules"/>).
    /// Rzuca <see cref="SettlementException"/> (mapowane na 4xx/5xx) lub
    /// <see cref="DuplicateSettlementException"/> (409) gdy operacja już rozliczona z tym rozrachunkiem.
    /// </summary>
    Task<SettlementResponseDto> CreateSettlementAsync(
        long documentSubiektId,
        SettlementCreateRequestDto request,
        CancellationToken ct);

    /// <summary>
    /// Stan rozliczenia dokumentu: pozostała kwota + lista rozliczeń. Zwraca null gdy dokument
    /// nie istnieje (-> 404). Rzuca <see cref="SettlementException"/>(NoRozrachunek) gdy dokument
    /// bez rozrachunku (-> 422).
    /// </summary>
    Task<SettlementStateResponseDto?> GetSettlementsAsync(long documentSubiektId, CancellationToken ct);

    /// <summary>
    /// Cofnij rozliczenie {rozliczenieId} rozrachunku dokumentu {documentSubiektId}
    /// (FinRozliczenie.Usun - rozkojarza rozrachunek/spłatę, NIE kasuje dokumentów).
    /// Rzuca <see cref="SettlementException"/>(SettlementNotFound/DocumentNotFound).
    /// </summary>
    Task DeleteSettlementAsync(long documentSubiektId, long rozliczenieId, CancellationToken ct);

    /// <summary>
    /// Lista operacji bankowych (BP/BW) z wyciągu - źródło bank_operation_subiekt_id do rozliczeń.
    /// </summary>
    Task<IReadOnlyList<BankOperationDto>> QueryBankOperationsAsync(
        BankOperationQueryRequestDto request,
        CancellationToken ct);

    /// <summary>
    /// Lista SUROWYCH przelewów z wyciągu (hb_Transakcja) - read-only, pula "do zaksięgowania".
    /// Sfera nie wystawia API do hb_Transakcja, więc most czyta przez read-only SQL.
    /// </summary>
    Task<IReadOnlyList<BankTransactionDto>> QueryBankTransactionsAsync(
        BankTransactionQueryRequestDto request,
        CancellationToken ct);

    /// <summary>
    /// Zaksięguj surowy przelew (hb_Transakcja) na operację bankową BP/BW (wariant B): Sfera tworzy
    /// operację (DodajOperacjeBankowa), most domyka link raw UPDATE hb_Transakcja (Sfera nie wystawia API
    /// hb_). Zwraca nzf_Id operacji + `linked` (zawsze true na sukcesie - most sam ustawia link).
    /// Jeśli transakcja już zaksięgowana → zwraca istniejącą (AlreadyBooked). Most NIE matchuje,
    /// dostaje rozkaz "zaksięguj hb_id". Rzuca <see cref="BankBookingException"/>.
    /// </summary>
    Task<BookResultDto> BookBankTransactionAsync(long hbId, long? contractorSubiektId, CancellationToken ct);

    /// <summary>
    /// Zwraca hb_idOperacjiBankowej dla transakcji (live), albo null gdy niezaksięgowana. Do re-walidacji
    /// idempotency-replay (czy zacache'owana operacja wciąż istnieje/jest powiązana).
    /// </summary>
    Task<long?> GetBookedOperationIdAsync(long hbId, CancellationToken ct);

    /// <summary>
    /// Wyślij e-Fakturę dokumentu (FS/KFS) do KSeF - idempotentny "advance" maszyny stanów
    /// StatusKSeF: sprawdź poprawność -> generuj -> wyślij -> (dla 'processing') dociągnij numer
    /// przez PobierzNumerKSeF. Zwraca stan końcowy; status 'sending'/'processing' = operacja
    /// w toku (kontroler -> 202, klient ponawia POST). Rzuca <see cref="KsefException"/>
    /// (mapowane na 4xx/5xx). Bez Idempotency-Key - źródłem prawdy jest StatusKSeF w Subiekcie.
    /// </summary>
    Task<KsefStatusResponseDto> SendInvoiceToKsefAsync(long documentSubiektId, CancellationToken ct);

    /// <summary>
    /// Czysty odczyt stanu KSeF dokumentu (StatusKSeF/NumerKSeF/DataNumeruKSeF) - niczego NIE
    /// dociąga (dokument w 'processing' aktualizuje się przez ponowny POST, nie GET).
    /// Null = dokument nie istnieje (-> 404).
    /// </summary>
    Task<KsefStatusResponseDto?> GetKsefStatusAsync(long documentSubiektId, CancellationToken ct);
}

public sealed record SferaHealthDto(
    string SubiektVersion,
    bool SessionActive,
    DateTimeOffset? LastInvoiceAt,
    string? LastError = null,
    // Własne połączenie SqlClient (raw SQL: /bank-transactions, /book, filtr nip, lookup NIP przy FS...) - niezależne
    // od sesji COM, więc sesja Sfery może być "active" przy padniętym SqlClient. null = nie sprawdzano.
    bool? SqlConnectionOk = null,
    string? SqlError = null,
    // v0.24.0 (StaQueueMonitor): joby czekające + wykonywany na wątku STA oraz czas trwania bieżącego. StaBusy = sonda sesji nie
    // zdążyła się wykonać w budżecie (STA zajęty długim jobem) - SessionActive jest wtedy ostatnim znanym stanem, nie wynikiem sondy.
    int QueueDepth = 0,
    double? StaBusyForSeconds = null,
    bool StaBusy = false);
