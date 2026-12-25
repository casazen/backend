using Casazen.Core.Agents;
using Xunit;

namespace Casazen.Tests.Unit.Agents;

public class GuestReplyGuardTests
{
    private static readonly GuestReplyFact[] House =
    [
        new("arrival", "The guests may enter from 15:00 on.", [GuestRequestTopics.EarlyCheckIn]),
        new("departure", "The guests leave by 10:00.", [GuestRequestTopics.LateCheckOut]),
        new("parking", "Il parcheggio è nel cortile e costa 12,50 euro al giorno. Il cancello chiude alle 23:30."),
        new("stay", "Arrival 2026-07-04, departure 2026-07-07, 3 nights, 2 adults, 0 children."),
        new("wifi", "It is in the guide of the stay, in the guest portal, for the guest only.", [GuestRequestTopics.Wifi]),
    ];

    [Theory]
    [InlineData("Potete entrare dalle 15.")]
    [InlineData("Potete entrare dalle 15:00, il cancello chiude alle 23.30.")]
    [InlineData("You can enter from 3 pm.")]
    [InlineData("Il parcheggio costa 12,50 € al giorno.")]
    [InlineData("The parking is 12.50 euros a day.")]
    [InlineData("Vi aspettiamo il 4 luglio per 3 notti.")]
    [InlineData("We are waiting for you on July 4th.")]
    [InlineData("La password del wifi è nella guida del soggiorno.")]
    [InlineData("Grazie a voi, buon soggiorno.")]
    public void Violation_WhatTheFactsSay_GoesThrough(string text) => Assert.Null(GuestReplyGuard.Violation(text, House));

    [Theory]
    [InlineData("Il parcheggio costa 10 euro.", GuestReplyGuard.Amount)]
    [InlineData("Il parcheggio costa dieci euro.", GuestReplyGuard.Amount)]
    [InlineData("Vi facciamo il 10% in meno.", GuestReplyGuard.Amount)]
    [InlineData("Potete entrare dalle 14.", GuestReplyGuard.Hour)]
    [InlineData("You can enter from 2 pm.", GuestReplyGuard.Hour)]
    [InlineData("Vi aspettiamo il 5 luglio.", GuestReplyGuard.Date)]
    [InlineData("Vi aspettiamo il 05/07.", GuestReplyGuard.Date)]
    [InlineData("La spiaggia è a 300 metri.", GuestReplyGuard.Number)]
    [InlineData("Certo, la casa è libera anche dopo.", GuestReplyGuard.Promise)]
    [InlineData("Vi facciamo uno sconto.", GuestReplyGuard.Promise)]
    [InlineData("Riceverete il rimborso.", GuestReplyGuard.Promise)]
    [InlineData("Your booking is confirmed.", GuestReplyGuard.Promise)]
    [InlineData("Il parcheggio è gratis.", GuestReplyGuard.Promise)]
    [InlineData("Sì, il cane può venire.", GuestReplyGuard.Unsupported)]
    [InlineData("La password è limone2026.", GuestReplyGuard.Secret)]
    [InlineData("Il codice è 4589.", GuestReplyGuard.Secret)]
    [InlineData("Scrivetemi a casa@example.com.", GuestReplyGuard.Contacts)]
    [InlineData("Chiamatemi al +39 333 0001122.", GuestReplyGuard.Contacts)]
    [InlineData("  ", GuestReplyGuard.Invalid)]
    public void Violation_WhatNobodySaid_IsStopped(string text, string violation) => Assert.Equal(violation, GuestReplyGuard.Violation(text, House));

    // The same words are true for a house that says them.
    [Fact]
    public void Violation_PromiseTheHouseMakes_GoesThrough() =>
        Assert.Null(GuestReplyGuard.Violation("The parking is free of charge.", [new GuestReplyFact("parking", "Il parcheggio è gratuito.")]));

    [Fact]
    public void Violation_TooLong_IsStopped() => Assert.Equal(GuestReplyGuard.Invalid, GuestReplyGuard.Violation(new string('a', GuestReplyGuard.MaxLength + 1), House));
}
