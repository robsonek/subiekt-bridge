namespace SubiektBridge.Api.Sfera;

/// <summary>Wiersz rozrachunku dokumentu (nz__Finanse, nzf_Typ 39/40): id, pozostało, kontrahent, waluta.</summary>
public readonly record struct SettlementRow(long Id, decimal Remaining, long? Contractor, string? Currency);

/// <summary>
/// Które dokumenty rozlicza /settlements i w którą stronę płyną pieniądze. Czyste funkcje bez COM
/// (tabela testowana w SettlementRulesTests). Typ dokumentu = <c>dok_Typ</c>, typy finansowe = kolumna DB
/// <c>nzf_Typ</c> (COM <c>Typ</c> różni się od niej od GT 1.17).
/// KFS ma zwykle dwa wiersze typu 40 (kupujący wyzerowany + płatnik otwarty), jak FS marketplace - wybór po
/// otwartej kwocie i kontrahencie operacji jest jednoznaczny. KFZ i pozostałe typy: świadomie poza zakresem.
/// </summary>
public static class SettlementRules
{
    private const int BankIncoming = 19;  // BP - wpłata bankowa
    private const int BankOutgoing = 20;  // BW - wypłata bankowa
    private const int Receivable = 39;    // należność
    private const int Payable = 40;       // zobowiązanie

    public static bool IsSupportedDocument(long docType) => Find(docType) is not null;

    /// <summary>nzf_Typ operacji bankowej właściwej dla dokumentu: 19 = BP (wpłata), 20 = BW (wypłata).</summary>
    public static int BankOperationTypeFor(long docType) => Require(docType).BankOperation;

    /// <summary>nzf_Typ rozrachunku właściwego dla dokumentu: 39 = należność, 40 = zobowiązanie.</summary>
    public static int ReceivableTypeFor(long docType) => Require(docType).Settlement;

    /// <summary>
    /// Wybór rozrachunku do rozliczenia: OTWARTY wiersz na kontrahencie operacji bankowej (dla FS/KFS marketplace =
    /// płatnik, nie kupujący). Gdy pasuje kilka, pierwszeństwo ma ten, który pokrywa kwotę; nadpłatę odrzuca wołający.
    /// </summary>
    public static SettlementRow SelectRow(
        IReadOnlyList<SettlementRow> rows, long? bankContractor, decimal amount, long documentSubiektId, long bankOperationSubiektId)
    {
        var open = rows.Where(r => r.Remaining > 0.005m).ToList();
        if (open.Count == 0)
        {
            throw new SettlementException(SettlementError.AlreadySettled,
                $"Rozrachunki dokumentu {documentSubiektId} sa juz rozliczone (brak otwartej kwoty) - dokument nie wymaga recznego rozliczenia (gotowka/auto?).");
        }
        var matching = open.Where(r => bankContractor.HasValue && r.Contractor == bankContractor.Value).ToList();
        if (matching.Count == 0)
        {
            throw new SettlementException(SettlementError.BankOperationContractorMismatch,
                $"Zaden otwarty rozrachunek dokumentu {documentSubiektId} nie jest na kontrahencie operacji bankowej {bankOperationSubiektId} (kontrahent={bankContractor}) - mozliwa platnosc karta/ratami (rozrachunek na centrum) lub zly przelew.");
        }
        return matching.FirstOrDefault(r => r.Remaining + 0.005m >= amount, matching[0]);
    }

    private static (int BankOperation, int Settlement)? Find(long docType) => docType switch
    {
        1 => (BankOutgoing, Payable),    // FZ
        2 => (BankIncoming, Receivable), // FS
        4 => (BankIncoming, Receivable), // RS (rachunek sprzedaży)
        6 => (BankOutgoing, Payable),    // KFS (zwrot dla kupującego)
        _ => null,
    };

    private static (int BankOperation, int Settlement) Require(long docType)
        => Find(docType) ?? throw new ArgumentOutOfRangeException(nameof(docType), docType, "Typ dokumentu nieobslugiwany w rozliczeniach");
}
