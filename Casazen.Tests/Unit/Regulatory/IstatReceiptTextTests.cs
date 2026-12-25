using Casazen.Core.Regulatory;
using Casazen.Core.Regulatory.Contracts;
using Casazen.Infrastructure.Regulatory.Services;
using Xunit;

namespace Casazen.Tests.Unit.Regulatory;

public sealed class IstatReceiptTextTests
{
    private const string Cin = "IT037006C2TEST0001";

    private static readonly DateOnly December = new(2026, 12, 1);

    private static readonly IstatReceiptHouse House = new("Casa del Faro TEST", Cin, "037006-CV-00123");

    private static readonly IstatReceiptReading Expected = new(12, 10, 41);

    [Theory]
    [InlineData("Periodo: 12/2026", "CIN: IT037006C2TEST0001", "Arrivi: 12", "Partenze: 10", "Presenze: 41")]
    [InlineData("Dichiarazione di dicembre 2026", "Struttura Casa del Faro TEST", "Totale arrivi 12", "Totale partenze 10", "Totale presenze 41")]
    [InlineData("Dal 01/12/2026 al 31/12/2026", "Codice 037006-CV-00123", "Arrivi totali 12", "Partenze totali 10", "Pernottamenti = 41")]
    [InlineData("Inviato il 04/01/2027 per 2026-12", "CIN IT037006C2TEST0001", "Arrivals 12", "Departures 10", "Nights 41")]
    public void Read_TheThreeNumbersOfTheMonthAndOfTheHouse(params string[] lines) => Assert.Equal(Expected, ReadLines(lines));

    [Fact]
    public void Read_ATableTakesTheRowOfTheTotal()
    {
        var reading = Read(
            (60, 700, "Dicembre 2026"), (60, 680, $"CIN {Cin}"),
            (60, 640, "Provenienza"), (200, 640, "Arrivi"), (300, 640, "Partenze"), (400, 640, "Presenze"),
            (60, 620, "Italia"), (200, 620, "8"), (300, 620, "7"), (400, 620, "20"),
            (60, 600, "Estero"), (200, 600, "4"), (300, 600, "3"), (400, 600, "21"),
            (60, 580, "Totale"), (200, 580, "12"), (300, 580, "10"), (400, 580, "41"));

        Assert.Equal(Expected, reading);
    }

    [Fact]
    public void Read_ATableWithoutATotalAndMoreRowsIsNotSummedUp() => Assert.Null(Read(
        (60, 700, "Dicembre 2026"), (60, 680, $"CIN {Cin}"),
        (60, 640, "Provenienza"), (200, 640, "Arrivi"), (300, 640, "Partenze"), (400, 640, "Presenze"),
        (60, 620, "Italia"), (200, 620, "8"), (300, 620, "7"), (400, 620, "20"),
        (60, 600, "Estero"), (200, 600, "4"), (300, 600, "3"), (400, 600, "21")));

    [Theory]
    [InlineData("Periodo: 11/2026", "CIN: IT037006C2TEST0001", "Arrivi: 12", "Presenze: 41")]
    [InlineData("Novembre 2026 e dicembre 2026", "CIN: IT037006C2TEST0001", "Arrivi: 12", "Presenze: 41")]
    [InlineData("Inviato il 04/12/2026", "CIN: IT037006C2TEST0001", "Arrivi: 12", "Presenze: 41")]
    [InlineData("Periodo: 12/2026", "CIN: IT037006C2TEST0002", "Arrivi: 12", "Presenze: 41")]
    [InlineData("Periodo: 12/2026", "CIN: IT037006C2TEST0002 Casa del Faro TEST", "Arrivi: 12", "Presenze: 41")]
    [InlineData("Periodo: 12/2026", "Struttura Casa del Porto TEST", "Arrivi: 12", "Presenze: 41")]
    [InlineData("Periodo: 12/2026", "CIN: IT037006C2TEST0001", "Arrivi: 12", "Arrivi: 13", "Presenze: 41")]
    [InlineData("Periodo: 12/2026", "CIN: IT037006C2TEST0001", "Arrivi: dodici", "Presenze: 41")]
    [InlineData("Periodo: 12/2026", "CIN: IT037006C2TEST0001", "Arrivi: 12")]
    [InlineData("Periodo: 12/2026", "Arrivi: 12", "Presenze: 41")]
    public void Read_AnotherMonthAnotherHouseOrADoubtSaysNothing(params string[] lines) => Assert.Null(ReadLines(lines));

    [Fact]
    public void IsOf_ComparesWhatTheReceiptSays()
    {
        var totals = new IstatMonthTotals(12, 10, 41);

        Assert.True(Expected.IsOf(totals));
        Assert.True((Expected with { Departures = null }).IsOf(totals));
        Assert.False((Expected with { Arrivals = 13 }).IsOf(totals));
        Assert.False((Expected with { Departures = 9 }).IsOf(totals));
        Assert.False((Expected with { Nights = 40 }).IsOf(totals));
    }

    private static IstatReceiptReading? ReadLines(string[] lines) => Read([.. lines.Select((line, at) => (60d, 700d - (at * 20), line))]);

    private static IstatReceiptReading? Read(params (double Left, double Bottom, string Text)[] texts) =>
        IstatReceiptText.Read(ReceiptPdf.WordsOf(AlloggiatiReceiptPdf.Lines(texts)), December, House);
}
