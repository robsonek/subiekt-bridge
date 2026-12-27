using SubiektBridge.Api.Sfera;
using Xunit;

namespace SubiektBridge.Tests;

/// <summary>
/// Czysta tabela „typ dokumentu → kierunek": które dokumenty /settlements rozlicza i z jaką operacją bankową.
/// RealSferaSession (COM) korzysta z tych samych metod - to jedyna część wyboru testowalna poza Windowsem.
/// </summary>
public class SettlementRulesTests
{
    [Theory]
    [InlineData(1, 20, 40)] // FZ  - wypłata BW, zobowiązanie
    [InlineData(2, 19, 39)] // FS  - wpłata BP, należność
    [InlineData(4, 19, 39)] // RS  - wpłata BP, należność
    [InlineData(6, 20, 40)] // KFS - wypłata BW (zwrot), zobowiązanie
    public void Supported_MapsDirection(long docType, int bankOperation, int receivable)
    {
        Assert.True(SettlementRules.IsSupportedDocument(docType));
        Assert.Equal(bankOperation, SettlementRules.BankOperationTypeFor(docType));
        Assert.Equal(receivable, SettlementRules.ReceivableTypeFor(docType));
    }

    [Theory]
    [InlineData(5)]  // KFZ
    [InlineData(9)]  // MM
    [InlineData(10)] // PZ
    [InlineData(-1)] // typ nieodczytany
    public void Unsupported_IsRejected(long docType)
    {
        Assert.False(SettlementRules.IsSupportedDocument(docType));
        Assert.Throws<ArgumentOutOfRangeException>(() => SettlementRules.BankOperationTypeFor(docType));
        Assert.Throws<ArgumentOutOfRangeException>(() => SettlementRules.ReceivableTypeFor(docType));
    }

    // Kształt KFS marketplace: kupujący wyzerowany (16001), płatnik otwarty (5000).
    private static readonly SettlementRow[] KfsRows =
    [
        new(101, 0m, 16001, "PLN"),
        new(102, 355m, 5000, "PLN"),
    ];

    [Fact]
    public void SelectRow_Kfs_PicksOpenPayerRow()
        => Assert.Equal(102, SettlementRules.SelectRow(KfsRows, 5000, 355m, 1, 2).Id);

    [Fact]
    public void SelectRow_Kfs_PartialAmount_PicksPayerRow()
        => Assert.Equal(102, SettlementRules.SelectRow(KfsRows, 5000, 200m, 1, 2).Id);

    [Theory]
    [InlineData(16001L)] // kupujący: jego wiersz jest zamknięty
    [InlineData(9999L)]  // obcy kontrahent
    [InlineData(null)]   // operacja bez kontrahenta
    public void SelectRow_ContractorWithoutOpenRow_IsMismatch(long? bankContractor)
    {
        var ex = Assert.Throws<SettlementException>(() => SettlementRules.SelectRow(KfsRows, bankContractor, 355m, 1, 2));
        Assert.Equal(SettlementError.BankOperationContractorMismatch, ex.Reason);
    }

    [Fact]
    public void SelectRow_AllClosed_IsAlreadySettled()
    {
        SettlementRow[] rows = [new(101, 0m, 5000, "PLN"), new(102, 0.004m, 5000, "PLN")];
        var ex = Assert.Throws<SettlementException>(() => SettlementRules.SelectRow(rows, 5000, 1m, 1, 2));
        Assert.Equal(SettlementError.AlreadySettled, ex.Reason);
    }

    [Fact]
    public void SelectRow_TwoOpenRowsOfOneContractor_PrefersRowCoveringAmount()
    {
        SettlementRow[] rows = [new(101, 50m, 5000, "PLN"), new(102, 120m, 5000, "PLN")];
        Assert.Equal(102, SettlementRules.SelectRow(rows, 5000, 100m, 1, 2).Id);
        Assert.Equal(101, SettlementRules.SelectRow(rows, 5000, 500m, 1, 2).Id); // żaden nie pokrywa - pierwszy, kwotę odrzuca wołający
    }
}
