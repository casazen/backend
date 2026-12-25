using Casazen.Core.Regulatory;
using Casazen.Infrastructure.Regulatory.Services;
using Xunit;

namespace Casazen.Tests.Unit.Regulatory;

public sealed class AlloggiatiReceiptReaderTests
{
    private static readonly DateOnly Day = new(2026, 12, 3);

    [Theory]
    [InlineData(1)]
    [InlineData(45)]
    [InlineData(1250)]
    public void Read_TheNumberIsTheOneBeforeTheRecords(int count) =>
        Assert.Equal(AlloggiatiReceiptReading.Of(count), AlloggiatiReceiptReader.Read(AlloggiatiReceiptPdf.Of(Day, count), Day));

    [Fact]
    public void Read_TheReceiptOfAnotherDayProvesNothing() =>
        Assert.Equal(AlloggiatiReceiptReading.Unreadable, AlloggiatiReceiptReader.Read(AlloggiatiReceiptPdf.Of(Day.AddDays(1), 4), Day));

    [Theory]
    [InlineData("03/12/2026", "")]
    [InlineData("03/12/2026", "4 5")]
    [InlineData("03/12/2026", "quattro")]
    [InlineData("", "4")]
    public void Read_ADoubtIsNotANumber(string day, string count) =>
        Assert.Equal(AlloggiatiReceiptReading.Unreadable, AlloggiatiReceiptReader.Read(AlloggiatiReceiptPdf.Of(day, count), Day));

    [Fact]
    public void Read_ATableWithItsLabelIsUnderstood()
    {
        var pdf = AlloggiatiReceiptPdf.Lines((60, 700, "DOCUMENTO DI TEST"), (60, 660, "Data di invio: 03/12/2026"), (60, 640, "Totale schedine: 7"));

        Assert.Equal(AlloggiatiReceiptReading.Of(7), AlloggiatiReceiptReader.Read(pdf, Day));
    }

    [Fact]
    public void Read_TwoDifferentNumbersAreADoubt()
    {
        var pdf = AlloggiatiReceiptPdf.Lines(
            (60, 700, "trasmesso in data 03/12/2026 numero 7 Schedine Alloggiati"),
            (60, 660, "trasmesso in data 03/12/2026 numero 9 Schedine Alloggiati"));

        Assert.Equal(AlloggiatiReceiptReading.Unreadable, AlloggiatiReceiptReader.Read(pdf, Day));
    }

    [Fact]
    public void Read_AFileThatIsNotAPdfProvesNothing() =>
        Assert.Equal(AlloggiatiReceiptReading.Unreadable, AlloggiatiReceiptReader.Read("not a pdf"u8.ToArray(), Day));

    [Fact]
    public void Read_ASentenceOnTwoLinesKeepsItsNumber()
    {
        var pdf = AlloggiatiReceiptPdf.Lines((60, 700, "ha correttamente trasmesso in data 03/12/2026 numero 12"), (60, 685, "Schedine Alloggiati alla Questura di COMO"));

        Assert.Equal(AlloggiatiReceiptReading.Of(12), AlloggiatiReceiptReader.Read(pdf, Day));
    }
}
