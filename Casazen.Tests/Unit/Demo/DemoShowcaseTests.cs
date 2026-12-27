using System.Text.Json;
using Casazen.Core.Agents.Services;
using Casazen.Core.Assistant;
using Casazen.Core.Billing.Services;
using Casazen.Core.Bookings;
using Casazen.Core.Condominium;
using Casazen.Core.Demo;
using Casazen.Core.Entities;
using Casazen.Core.GuestPortal;
using Casazen.Core.Identity.Contracts;
using Casazen.Core.Leases;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Enums;
using Casazen.Core.Models;
using Casazen.Core.Options;
using Casazen.Core.Regulatory;
using Casazen.Core.ServiceRequests;
using Casazen.Core.Services;
using Casazen.Core.Settlement;
using Casazen.Core.SiteProfile;
using Casazen.Core.Suppliers;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data.Seeds;
using Casazen.Infrastructure.Events;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Casazen.Tests.Unit.Services;
using Xunit;

namespace Casazen.Tests.Unit.Demo;

public class DemoShowcaseTests
{
    [Fact]
    public void WorkspaceChoice_Catalog_ContainsPrimaryAndDemo()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.WorkspaceChoice, DemoShowcaseCatalog.Scenarios);
        var choices = DemoShowcaseCatalog.WorkspaceChoices;
        Assert.Single(choices, c => c.Primary);
        Assert.Contains(choices, c => !c.Primary);
    }

    [Fact]
    public void SearchVisibility_Catalog_DistinguishesZeroAndMissingClicks()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.SearchVisibility, DemoShowcaseCatalog.Scenarios);
        Assert.Contains(DemoShowcaseCatalog.SearchVisibility, page => page.Clicks == null);
        Assert.Contains(DemoShowcaseCatalog.SearchVisibility, page => page.Clicks == 0);
        Assert.Contains(DemoShowcaseCatalog.SearchVisibility, page => page.Status == "indexed" && page.Clicks > 0);
    }

    [Fact]
    public void SupplierCalendarReads_DistinguishDisabledWaitingAndReadSubscriptions()
    {
        var samples = DemoShowcaseCatalog.SupplierCalendarReads;
        Assert.Contains(samples, item => !item.ExportEnabled && item.MinutesSinceRead is null);
        Assert.Contains(samples, item => item.ExportEnabled && item.MinutesSinceRead is null);
        Assert.Contains(samples, item => item.ExportEnabled && item.MinutesSinceRead >= 0);
    }

    [Fact]
    public void WorkspaceAddons_ShowIndependentAiAndSdiAccess()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.WorkspaceAddons, DemoShowcaseCatalog.Scenarios);
        var selections = DemoShowcaseCatalog.WorkspacePlans.Concat(DemoShowcaseCatalog.WorkspaceAddons).ToList();
        Assert.All(selections, s => Assert.Null(s.Validate(CommercialCatalogs.Base31)));
        Assert.Equal(4, selections.Select(s => (s.Addons.Contains("ai"), s.Addons.Contains("sdi"))).Distinct().Count());
    }

    [Fact]
    public void WorkspacePlans_HostAndAgencyUseValidatedBaseSelections()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.WorkspacePlans, DemoShowcaseCatalog.Scenarios);
        var selections = DemoShowcaseCatalog.WorkspacePlans;
        Assert.All(selections, s => Assert.Null(s.Validate(CommercialCatalogs.Base31)));
        Assert.Empty(Assert.Single(selections, s => s.Profile == "owner").Addons);
        Assert.Contains("ai", Assert.Single(selections, s => s.Profile == "agency").Addons);
        Assert.All(selections, s => Assert.True(CommercialPricing.IsIncluded(Enum.Parse<PlanTier>(s.PlanTier), CommercialAddon.Pricing, s.Catalog!.Value)));
    }

    [Fact]
    public void ArrivalAccess_ShowsEarlyArrivalWithAndWithoutConfirmedPayment()
    {
        var examples = DemoShowcaseCatalog.ArrivalAccessExamples;
        Assert.Single(examples, e => e.ExtraStatus == GuestHostExtraStatus.Paid);
        Assert.Single(examples, e => e.ExtraStatus == GuestHostExtraStatus.Requested);
        Assert.All(examples, example =>
        {
            Assert.Equal(DemoShowcaseCatalog.Scenario.ArrivalAccess, example.Scenario);
            var property = Assert.Single(DemoShowcaseCatalog.Properties, p => p.Key == example.PropertyKey);
            var stay = Assert.Single(property.Bookings, b => b.Key == example.BookingKey);
            Assert.Equal(BookingStatus.Confirmed, stay.Status);
            Assert.True(example.EarlyCheckIn < BookingFlowRules.FallbackCheckInTime);
        });
    }

    [Fact]
    public void GuestExtraPayAfterApproval_ShowsRequestPaymentDueAndPaid()
    {
        var examples = DemoShowcaseCatalog.GuestExtraPaymentExamples;
        Assert.Equal(
            [GuestHostExtraStatus.Requested, GuestHostExtraStatus.ReadyToPay, GuestHostExtraStatus.Paid],
            examples.Select(e => e.Status));
        Assert.All(examples, example =>
        {
            Assert.Equal(DemoShowcaseCatalog.Scenario.GuestExtraPayAfterApproval, example.Scenario);
            Assert.Contains("TEST", example.ExtraName, StringComparison.Ordinal);
            Assert.True(example.Amount > 0);
            Assert.Equal(example.Status == GuestHostExtraStatus.ReadyToPay, example.PaymentDueInHours is > 0 and <= 48);
            var property = Assert.Single(DemoShowcaseCatalog.Properties, p => p.Key == example.PropertyKey);
            Assert.Equal(BookingStatus.Confirmed, Assert.Single(property.Bookings, b => b.Key == example.BookingKey).Status);
        });
    }

    [Fact]
    public void PlannerCompactGroups_ValidShortCodesInExistingGroups()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.PlannerCompactGroups, DemoShowcaseCatalog.Scenarios);
        Assert.All(DemoShowcaseCatalog.PropertyGroupExamples, group =>
        {
            Assert.Contains("TEST", group.Name, StringComparison.Ordinal);
            Assert.True(Casazen.Core.Properties.Services.PropertyPlannerIdentity.IsValidColor(group.Color));
        });
        var identities = DemoShowcaseCatalog.PlannerIdentityExamples;
        Assert.Equal(identities.Count, identities.Select(i => i.ShortCode).Distinct(StringComparer.Ordinal).Count());
        Assert.All(identities, identity =>
        {
            Assert.True(Casazen.Core.Properties.Services.PropertyPlannerIdentity.IsValidShortCode(identity.ShortCode));
            Assert.True(Casazen.Core.Properties.Services.PropertyPlannerIdentity.IsValidPlannerName(identity.PlannerName));
            Assert.Single(DemoShowcaseCatalog.PropertyGroupExamples, g => g.Name == identity.GroupName);
            Assert.Single(DemoShowcaseCatalog.Properties, p => p.Key == identity.PropertyKey);
        });
    }

    [Fact]
    public void BookingWorkspaceNotes_OneNotePerAudienceAndAPartialPaymentLink()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.BookingWorkspaceNotes, DemoShowcaseCatalog.Scenarios);
        Assert.Equal(Enum.GetValues<Casazen.Core.Bookings.Enums.BookingNoteAudience>(), DemoShowcaseCatalog.BookingNoteExamples.Select(n => n.Audience));
        Assert.All(DemoShowcaseCatalog.BookingNoteExamples, note =>
        {
            Assert.Contains("TEST", note.Text, StringComparison.Ordinal);
            Assert.InRange(note.Text.Length, 1, Casazen.Core.Bookings.Entities.BookingNote.TextMaxLength);
            var property = Assert.Single(DemoShowcaseCatalog.Properties, p => p.Key == note.PropertyKey);
            Assert.Single(property.Bookings, b => b.Key == note.BookingKey);
        });
        var link = Assert.Single(DemoShowcaseCatalog.PaymentLinkExamples);
        Assert.True(link.Amount > 0m);
        Assert.InRange(link.Description.Length, 1, Casazen.Core.Services.BookingPaymentLinkOptions.DescriptionMaxLength);
    }

    [Fact]
    public void BookingStayTerms_CatalogPolicyAndAGuestLanguageFromTheCountry()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.BookingStayTerms, DemoShowcaseCatalog.Scenarios);
        Assert.All(DemoShowcaseCatalog.StayTermsExamples, example =>
        {
            Assert.Contains(example.CancellationPolicySlug, new[] { "ampia", "intermedia" });
            var language = Assert.IsType<Casazen.Core.Bookings.Services.BookingGuestLanguage>(
                Casazen.Core.Bookings.Services.BookingGuestLanguage.Of(null, example.GuestCountry));
            Assert.NotEqual("it", language.Language);
            var property = Assert.Single(DemoShowcaseCatalog.Properties, p => p.Key == example.PropertyKey);
            Assert.Single(property.Bookings, b => b.Key == example.BookingKey);
        });
    }

    [Fact]
    public void BookingMoneyFiscal_LinesOfABookingWithAnIssuedTestDocument()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.BookingMoneyFiscal, DemoShowcaseCatalog.Scenarios);
        Assert.Contains(DemoShowcaseCatalog.FiscalLineExamples, e => e.State == Casazen.Core.Bookings.Services.BookingLineFiscalState.Issued);
        Assert.All(DemoShowcaseCatalog.FiscalLineExamples, example =>
        {
            AssertBookingExists(example.PropertyKey, example.BookingKey);
            if (example.State == Casazen.Core.Bookings.Services.BookingLineFiscalState.Issued)
                Assert.StartsWith("TEST-", example.DocumentNumber);
            else
                Assert.Null(example.DocumentNumber);
        });
    }

    [Fact]
    public void BookingCharges_OnePaidAndOneToCollect()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.BookingCharges, DemoShowcaseCatalog.Scenarios);
        Assert.Equal([true, false], DemoShowcaseCatalog.BookingChargeExamples.Select(e => e.Settled));
        Assert.All(DemoShowcaseCatalog.BookingChargeExamples, example =>
        {
            AssertBookingExists(example.PropertyKey, example.BookingKey);
            Assert.Contains("TEST", example.Name);
            Assert.InRange(example.Amount, 0.01m, Casazen.Core.Bookings.Contracts.BookingChargeRules.MaxAmount);
        });
    }

    [Fact]
    public void OwnerNetAdjustment_OneCountedAndOneWaiting()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.OwnerNetAdjustment, DemoShowcaseCatalog.Scenarios);
        Assert.Contains(DemoShowcaseCatalog.OwnerNetAdjustmentExamples, e => e.Posted);
        Assert.Contains(DemoShowcaseCatalog.OwnerNetAdjustmentExamples, e => !e.Posted);
        Assert.All(DemoShowcaseCatalog.OwnerNetAdjustmentExamples, example =>
        {
            AssertBookingExists(example.PropertyKey, example.BookingKey);
            Assert.True(example.Amount > 0);
            Assert.Contains("TEST", example.Description, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void InboxCounts_NeverCountMoreThanTheThreads()
    {
        var example = DemoShowcaseCatalog.InboxCountsExample;

        Assert.Contains(example.Scenario, DemoShowcaseCatalog.Scenarios);
        Assert.InRange(example.Unread, 1, example.GuestThreads);
        Assert.InRange(example.ToRespond, 1, example.GuestThreads);
        Assert.InRange(example.Suppliers, 1, example.Unread);
        Assert.True(example.Reviews > 0);
    }

    [Fact]
    public void DashboardMoney_ASupportedCurrency_AndNoMoreToCollectThanTheRevenue()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.DashboardMoney, DemoShowcaseCatalog.Scenarios);
        Assert.All(DemoShowcaseCatalog.DashboardMoneyExamples, example =>
        {
            AssertBookingExists(example.PropertyKey, example.BookingKey);
            Assert.True(Casazen.Core.Services.StayCurrency.IsSupported(example.Currency));
            Assert.InRange(example.ToCollect, 0m, example.Revenue);
        });
    }

    [Fact]
    public void PaymentReminder_TheLastLinkIsOldEnoughToRemindAgain()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.PaymentReminder, DemoShowcaseCatalog.Scenarios);
        Assert.All(DemoShowcaseCatalog.PaymentReminderExamples, example =>
        {
            AssertBookingExists(example.PropertyKey, example.BookingKey);
            Assert.True(example.HoursSinceLastLink >= Casazen.Core.Services.BookingPaymentLinkOptions.ReminderMinimumHoursBetween);
        });
    }

    [Fact]
    public void BookingGuestSlots_MoreSlotsThanGuestsSaved_WithATestDocument()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.BookingGuestSlots, DemoShowcaseCatalog.Scenarios);
        Assert.All(DemoShowcaseCatalog.GuestSlotExamples, example =>
        {
            AssertBookingExists(example.PropertyKey, example.BookingKey);
            Assert.True(example.ExpectedGuests > 1);
            Assert.StartsWith("TEST", example.DocumentNumber, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void GuestSlotsAlloggiati_TheStayStatusAndARoleThatSeesNoPersonalData()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.GuestSlotsAlloggiati, DemoShowcaseCatalog.Scenarios);
        Assert.All(DemoShowcaseCatalog.GuestSlotAlloggiatiExamples, example =>
        {
            AssertBookingExists(example.PropertyKey, example.BookingKey);
            var role = Assert.Single(Casazen.Core.Authorization.OrgRoleCatalog.SeededRoles, r => r.RoleKey == example.HiddenForRole && r.ContextKey == "short-rent");
            Assert.DoesNotContain("guest.read", role.Permissions);
        });
    }

    [Fact]
    public void BookingRowToCollect_APartPaymentLeavesSomethingToCollect()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.BookingRowToCollect, DemoShowcaseCatalog.Scenarios);
        Assert.All(DemoShowcaseCatalog.BookingRowToCollectExamples, example =>
        {
            var booking = AssertBookingExists(example.PropertyKey, example.BookingKey);
            Assert.Equal(BookingStatus.Confirmed, booking.Status);
            Assert.True(example.Paid > 0m);
        });
    }

    [Fact]
    public void PaymentVoid_AManualPaymentWithATestReason()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.PaymentVoid, DemoShowcaseCatalog.Scenarios);
        Assert.All(DemoShowcaseCatalog.PaymentVoidExamples, example =>
        {
            AssertBookingExists(example.PropertyKey, example.BookingKey);
            Assert.NotEqual(PaymentMethod.CreditCard, example.Method);
            Assert.Contains("TEST", example.Reason, StringComparison.Ordinal);
            Assert.True(example.Reason.Length <= Payment.VoidReasonMaxLength);
        });
    }

    [Fact]
    public void NotificationCenter_TheToDoFlagFollowsTheType_AndAnInformativeRowIsThere()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.NotificationCenterToDo, DemoShowcaseCatalog.Scenarios);
        Assert.All(DemoShowcaseCatalog.NotificationCenterExamples, example =>
        {
            Assert.Equal(example.ToDo, Casazen.Core.Notifications.Services.InAppNotificationToDo.IsToDo(example.Type));
            Assert.True(Casazen.Core.Notifications.Services.InAppNotificationToDo.IsValidDays(example.DaysAgo));
        });
        Assert.Contains(DemoShowcaseCatalog.NotificationCenterExamples, example => !example.ToDo);
    }

    [Fact]
    public void CompliancePlaces_TheItemNamesThePlannerCodeOfItsProperty()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.CompliancePlaces, DemoShowcaseCatalog.Scenarios);
        Assert.All(DemoShowcaseCatalog.CompliancePlaceExamples, example =>
        {
            AssertBookingExists(example.PropertyKey, example.BookingKey);
            Assert.Contains(DemoShowcaseCatalog.PlannerIdentityExamples, identity =>
                identity.PropertyKey == example.PropertyKey && identity.ShortCode == example.ShortCode);
        });
    }

    [Fact]
    public void SupplierStayCounts_PointAtAJobWithAProperty()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.SupplierStayCounts, DemoShowcaseCatalog.Scenarios);
        Assert.All(DemoShowcaseCatalog.SupplierStayCountExamples, example =>
        {
            Assert.Single(DemoShowcaseCatalog.ServiceWorkProofExamples, job => job.Key == example.ServiceRequestKey);
            Assert.True(example.Guests > 0);
            Assert.True(example.Beds > 0);
        });
    }

    [Fact]
    public void BookingMove_AConfirmedStayOfTheHostMovesToAnotherUnit()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.BookingMove, DemoShowcaseCatalog.Scenarios);
        Assert.All(DemoShowcaseCatalog.BookingMoveExamples, example =>
        {
            var booking = AssertBookingExists(example.PropertyKey, example.BookingKey);
            Assert.NotEqual(example.PropertyKey, example.TargetPropertyKey);
            Assert.Single(DemoShowcaseCatalog.Properties, p => p.Key == example.TargetPropertyKey);
            Assert.Equal(BookingStatus.Confirmed, booking.Status);
            Assert.False(Casazen.Core.Services.FiscalCopy.IsOtaBookingSource(booking.Source));
            Assert.True(booking.CheckInOffsetDays > 0);
        });
    }

    [Fact]
    public void ManagementAgents_EachRequestFindsItsDataInTheDemo()
    {
        Assert.Equal(
            new[]
            {
                AgentSpecialistKeys.Accounting, AgentSpecialistKeys.Marketing, AgentSpecialistKeys.Prices, AgentSpecialistKeys.Properties, AgentSpecialistKeys.Revenue,
            }.Order(StringComparer.Ordinal),
            DemoShowcaseCatalog.ManagementAgentRequests.Select(request => request.Specialist).Order(StringComparer.Ordinal));
        Assert.All(DemoShowcaseCatalog.ManagementAgentRequests, request =>
        {
            var property = Assert.Single(DemoShowcaseCatalog.Properties, p => p.Key == request.PropertyKey);
            Assert.Equal(RentalMode.Short, property.Mode);
            Assert.True(property.NightlyRate > 0);
            Assert.False(string.IsNullOrWhiteSpace(request.Italian) || string.IsNullOrWhiteSpace(request.English));
            Assert.Equal(request.Specialist == AgentSpecialistKeys.Properties, !property.Publish);
            if (request.OwnerKey is { } owner)
            {
                Assert.Contains(Assert.Single(DemoShowcaseCatalog.PropertyOwners, o => o.Key == owner).LastName, request.Italian, StringComparison.Ordinal);
                Assert.Contains(DemoShowcaseCatalog.PropertyOwnerships, share => share.OwnerKey == owner && share.PropertyKey == request.PropertyKey);
            }
        });
    }

    private static DemoBookingTemplate AssertBookingExists(string propertyKey, string bookingKey)
    {
        var property = Assert.Single(DemoShowcaseCatalog.Properties, p => p.Key == propertyKey);
        return Assert.Single(property.Bookings, b => b.Key == bookingKey);
    }

    [Fact]
    public void OwnerBookingNet_CascadeAddsUpAndPointsAtABooking()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.OwnerBookingNet, DemoShowcaseCatalog.Scenarios);
        Assert.All(DemoShowcaseCatalog.OwnerBookingNetExamples, example =>
        {
            Assert.Contains("TEST", example.OwnerName, StringComparison.Ordinal);
            Assert.InRange(example.SharePercent, 0.01m, 100m);
            Assert.True(example.Stay > 0m && example.ChannelCommission <= 0m && example.AgencyCommission <= 0m && example.Costs <= 0m);
            var lines = Casazen.Core.Owners.Services.OwnerBookingNetRules.Cascade(
            [
                (Casazen.Core.Entities.Enums.OwnerLedgerEntryType.BookingRevenue, example.Stay),
                (Casazen.Core.Entities.Enums.OwnerLedgerEntryType.ChannelFee, example.ChannelCommission),
                (Casazen.Core.Entities.Enums.OwnerLedgerEntryType.AgencyCommission, example.AgencyCommission),
                (Casazen.Core.Entities.Enums.OwnerLedgerEntryType.OwnerCharge, example.Costs),
            ]);
            Assert.True(Casazen.Core.Owners.Services.OwnerBookingNetRules.NetOf(lines) > 0m);
            var property = Assert.Single(DemoShowcaseCatalog.Properties, p => p.Key == example.PropertyKey);
            Assert.Single(property.Bookings, b => b.Key == example.BookingKey);
        });
    }

    [Fact]
    public void StayJourneyBlocked_UsesAnAllowedThresholdAndOnlyOptionalSteps()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.StayJourneyBlocked, DemoShowcaseCatalog.Scenarios);
        var settings = DemoShowcaseCatalog.StayJourneySettingsExample;
        Assert.Contains(settings.BlockedThresholdHours, Casazen.Core.Operations.Services.StayJourneyPolicy.AllowedThresholds);
        Assert.All(settings.DisabledSteps, step =>
        {
            Assert.Contains(step, Casazen.Core.Operations.Services.StayStepKeys.Ordered);
            Assert.DoesNotContain(step, Casazen.Core.Operations.Services.StayStepKeys.Required);
        });
        Assert.All(DemoShowcaseCatalog.StayJourneyBookingExamples, example =>
        {
            Assert.Contains(example.BlockedReason, new[] { "checkin", "identity" });
            var property = Assert.Single(DemoShowcaseCatalog.Properties, p => p.Key == example.PropertyKey);
            Assert.Single(property.Bookings, b => b.Key == example.BookingKey);
        });
    }

    [Fact]
    public void PropertyAccessFields_AreValidFieldsOnExistingProperties_AndNoSecretIsPublic()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.PropertyAccessFields, DemoShowcaseCatalog.Scenarios);
        Assert.NotEmpty(DemoShowcaseCatalog.AccessFieldExamples);
        Assert.Contains(DemoShowcaseCatalog.AccessFieldExamples, f => f.Type == Casazen.Core.Properties.Enums.AccessFieldType.Secret);
        Assert.All(DemoShowcaseCatalog.AccessFieldExamples, field =>
        {
            Assert.Null(Casazen.Core.Properties.Services.PropertyAccessFieldRules.InvalidFieldOf(
                field.Key, field.Label, field.Type, field.Visibility, field.Value, creating: true));
            Assert.False(field.Type == Casazen.Core.Properties.Enums.AccessFieldType.Secret
                && field.Visibility == Casazen.Core.Properties.Enums.AccessFieldVisibility.Public);
            Assert.Contains("TEST", field.Label, StringComparison.Ordinal);
            Assert.Single(DemoShowcaseCatalog.Properties, p => p.Key == field.PropertyKey);
        });
        Assert.Equal(DemoShowcaseCatalog.AccessFieldExamples.Count, DemoShowcaseCatalog.AccessFieldExamples.Select(f => (f.PropertyKey, f.Key)).Distinct().Count());
    }

    [Fact]
    public void CheckinQueueCases_UseKnownReasonsAndAlertsOnExistingBookings()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.CheckinQueueCases, DemoShowcaseCatalog.Scenarios);
        Assert.NotEmpty(DemoShowcaseCatalog.CheckinQueueExamples);
        Assert.All(DemoShowcaseCatalog.CheckinQueueExamples, example =>
        {
            if (example.CaseReason is { } reason)
                Assert.Contains(reason, Casazen.Core.CheckIn.Services.CheckinCaseReasons.All);
            if (example.Alert is { } alert)
                Assert.Contains(alert, Casazen.Core.CheckIn.Services.CheckinQueueEvents.All);
            var property = Assert.Single(DemoShowcaseCatalog.Properties, p => p.Key == example.PropertyKey);
            Assert.Single(property.Bookings, b => b.Key == example.BookingKey);
        });
    }

    [Fact]
    public void StayTasksPanel_UsesKnownTypesOnExistingBookings()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.StayTasksPanel, DemoShowcaseCatalog.Scenarios);
        Assert.NotEmpty(DemoShowcaseCatalog.StayTaskExamples);
        Assert.All(DemoShowcaseCatalog.StayTaskExamples, example =>
        {
            Assert.Contains(example.Type, Casazen.Core.Operations.Services.StayTaskTypes.All);
            var property = Assert.Single(DemoShowcaseCatalog.Properties, p => p.Key == example.PropertyKey);
            Assert.Single(property.Bookings, b => b.Key == example.BookingKey);
        });
    }

    [Fact]
    public void GuestExtraDefaultTime_MovesTheStayOfTheDemoHome()
    {
        var examples = DemoShowcaseCatalog.GuestExtraDefaultTimeExamples;
        Assert.Contains(DemoShowcaseCatalog.Scenario.GuestExtraDefaultTime, DemoShowcaseCatalog.Scenarios);
        Assert.Contains(examples, e => e.Calendar == GuestHostExtraCalendar.LateCheckOut && e.Status == GuestHostExtraStatus.Paid);
        Assert.Contains(examples, e => e.Calendar == GuestHostExtraCalendar.EarlyCheckIn && e.Status == GuestHostExtraStatus.Requested);
        Assert.All(examples, example =>
        {
            Assert.Equal(DemoShowcaseCatalog.Scenario.GuestExtraDefaultTime, example.Scenario);
            Assert.Contains("TEST", example.ExtraName, StringComparison.Ordinal);
            Assert.True(example.Amount > 0);
            var property = Assert.Single(DemoShowcaseCatalog.Properties, p => p.Key == example.PropertyKey);
            Assert.Equal(BookingStatus.Confirmed, Assert.Single(property.Bookings, b => b.Key == example.BookingKey).Status);
            var extra = new GuestHostExtra { Calendar = example.Calendar, DefaultTime = example.DefaultTime };
            Assert.Equal(example.DefaultTime, GuestExtraDefaultTime.For(extra, property.Profile?.CheckInFrom, property.Profile?.CheckOutBy));
        });
    }

    [Fact]
    public void GuestExtraRequestInbox_ShowsEveryTabWithNoteAndDeclineReason()
    {
        var examples = DemoShowcaseCatalog.GuestExtraRequestExamples;
        Assert.Equal(
            [GuestHostExtraStatus.Requested, GuestHostExtraStatus.ReadyToPay, GuestHostExtraStatus.Paid, GuestHostExtraStatus.Declined],
            examples.Select(e => e.Status));
        Assert.Contains(DemoShowcaseCatalog.Scenario.GuestExtraRequestInbox, DemoShowcaseCatalog.Scenarios);
        Assert.Contains(examples, e => e.Status == GuestHostExtraStatus.Requested && e.GuestNote is { Length: <= 300 } && e.Calendar is not null);
        Assert.Contains(examples, e => e.Status == GuestHostExtraStatus.Declined && e.DeclineReason is not null);
        Assert.All(examples, example =>
        {
            Assert.Equal(DemoShowcaseCatalog.Scenario.GuestExtraRequestInbox, example.Scenario);
            Assert.Contains("TEST", example.ExtraName, StringComparison.Ordinal);
            Assert.True(example.Amount > 0);
            var property = Assert.Single(DemoShowcaseCatalog.Properties, p => p.Key == example.PropertyKey);
            Assert.Equal(BookingStatus.Confirmed, Assert.Single(property.Bookings, b => b.Key == example.BookingKey).Status);
        });
    }

    [Fact]
    public void GuestExtrasCart_PaysAnInstantAndAnApprovedExtraTogether()
    {
        var examples = DemoShowcaseCatalog.GuestExtraCartExamples;
        Assert.Contains(DemoShowcaseCatalog.Scenario.GuestExtrasCart, DemoShowcaseCatalog.Scenarios);
        Assert.Contains(examples, e => !e.Approved && e.Quantity > 1);
        Assert.Contains(examples, e => e.Approved);
        Assert.InRange(examples.Count, 2, Casazen.Infrastructure.GuestPortal.GuestHostExtraService.CartLimit);
        Assert.Single(examples.Select(e => (e.PropertyKey, e.BookingKey)).Distinct());
        Assert.All(examples, example =>
        {
            Assert.Equal(DemoShowcaseCatalog.Scenario.GuestExtrasCart, example.Scenario);
            Assert.Contains("TEST", example.ExtraName, StringComparison.Ordinal);
            Assert.True(example.UnitPrice > 0);
            var property = Assert.Single(DemoShowcaseCatalog.Properties, p => p.Key == example.PropertyKey);
            Assert.Equal(BookingStatus.Confirmed, Assert.Single(property.Bookings, b => b.Key == example.BookingKey).Status);
        });
    }

    [Fact]
    public void StayOperations_ShowsAgreedHoursAndCleaningAfterLateCheckout()
    {
        var example = Assert.Single(DemoShowcaseCatalog.StayOperationsExamples);
        Assert.Contains(example.Scenario, DemoShowcaseCatalog.Scenarios);
        var property = Assert.Single(DemoShowcaseCatalog.Properties, p => p.Key == example.PropertyKey);
        var stay = Assert.Single(property.Bookings, b => b.Key == example.BookingKey);
        Assert.Equal(BookingStatus.Confirmed, stay.Status);
        Assert.Equal(GuestHostExtraStatus.Paid, example.ExtraStatus);
        Assert.True(example.EarlyCheckIn < BookingFlowRules.FallbackCheckInTime);
        Assert.True(example.LateCheckOut > BookingFlowRules.FallbackCheckOutTime);
        Assert.True(example.CleaningStart > example.LateCheckOut);
        Assert.Equal(ServiceRequestStatus.PresoInCarico, example.CleaningStatus);
        Assert.Contains("TEST", example.CleaningSupplier);
    }

    [Fact]
    public void GuidedCheckoutHistory_ShowsAStayThatStartedTheWizardBeforeDeparture()
    {
        var house = Assert.Single(DemoShowcaseCatalog.Properties, p => p.Scenarios.Contains(DemoShowcaseCatalog.Scenario.GuidedCheckoutHistory));
        var stay = Assert.Single(house.Bookings, b => b.GuidedCheckoutStarted);
        Assert.Equal(BookingStatus.CheckedOut, stay.Status);
        Assert.Contains(DemoShowcaseCatalog.Scenario.GuidedCheckoutHistory, DemoShowcaseCatalog.Scenarios);
    }

    [Fact]
    public void OnSiteRequestInlineLookup_ShowsTheCodeOnlyWhileAwaitingApprovalInTheseExamples()
    {
        var examples = DemoShowcaseCatalog.OnSiteRequestExamples;
        var pending = Assert.Single(examples, row => row.Outcome == CheckoutOutcomeState.AwaitingHostApproval);
        Assert.True(BookingCodes.TryNormalize(pending.BookingCode, out _));
        Assert.Null(Assert.Single(examples, row => row.Outcome == CheckoutOutcomeState.Declined).BookingCode);
        Assert.Null(Assert.Single(examples, row => row.Outcome == CheckoutOutcomeState.Expired).BookingCode);
    }

    [Fact]
    public void OnSiteCardGuarantee_PartialReceiptLeavesOnlyTheUnpaidBalance()
    {
        var example = Assert.Single(DemoShowcaseCatalog.OnSiteGuaranteeExamples);
        Assert.Equal(PaymentOption.OnSite, example.Option);
        Assert.Equal(152m, example.Authorized - example.PaidOnSite);
        Assert.Equal(4, example.LastFour.Length);
        Assert.Equal(DemoShowcaseCatalog.Scenario.OnSiteCardGuarantee, example.Scenario);
    }

    [Fact]
    public void PaymentRecovery_HasAnOpenBalanceAndAReminderRecipient()
    {
        var stay = Assert.Single(DemoShowcaseCatalog.Properties.SelectMany(p => p.Bookings),
            booking => booking.Scenario == DemoShowcaseCatalog.Scenario.PaymentRecovery);
        var payment = Assert.Single(stay.Payments!);
        Assert.Equal(PaymentStatus.Pending, payment.Status);
        Assert.Equal(stay.AgreedTotal, payment.Amount);
        Assert.EndsWith("@example.com", stay.Email);
    }

    [Fact]
    public void MenuCounters_DemoHasAPaymentToCollect()
    {
        var property = Assert.Single(DemoShowcaseCatalog.Properties, p => p.Scenarios.Contains(DemoShowcaseCatalog.Scenario.MenuCounters));
        Assert.Contains(property.Bookings.SelectMany(b => b.Payments ?? []), p => p.Status is PaymentStatus.Pending or PaymentStatus.Processing);
    }

    [Fact]
    public void GuestGuideSections_DemoHomeHasACompleteRecyclingSection()
    {
        var home = Assert.Single(DemoShowcaseCatalog.Properties, p => p.Scenarios.Contains(DemoShowcaseCatalog.Scenario.GuestGuideSections));
        Assert.True(home.HouseGuide!.Content!.IsValid());
        var section = Assert.Single(home.HouseGuide.Content.Sections);
        Assert.Equal("Raccolta differenziata", section.Title);
        var paragraph = Assert.Single(home.HouseGuide.Content.Layout![section.Id.ToString()]);
        Assert.Equal(section.Text!.Length, paragraph.Runs.Sum(run => run.Size));
        Assert.Contains(paragraph.Runs, run => run.Style == 1);
        Assert.Contains(DemoShowcaseCatalog.Scenario.GuestGuideSections, DemoShowcaseCatalog.Scenarios);
    }

    [Fact]
    public void AssistantSourcesConflict_TheGuideAndTheListingOfTheHomeDisagreeOnTheCheckIn()
    {
        var home = Assert.Single(DemoShowcaseCatalog.Properties, p => p.Scenarios.Contains(DemoShowcaseCatalog.Scenario.AssistantSourcesConflict));
        var listing = new Property { Name = home.Name, CheckInFrom = home.Profile!.CheckInFrom, CheckOutBy = home.Profile.CheckOutBy };

        var conflict = Assert.Single(KnowledgeConflicts.Detect(listing, home.HouseGuide));

        Assert.Equal(KnowledgeConflicts.CheckInTime, conflict.Code);
        Assert.Contains("TEST", home.HouseGuide!.CheckInHours, StringComparison.Ordinal);
        Assert.Contains(DemoShowcaseCatalog.Scenario.AssistantSourcesConflict, DemoShowcaseCatalog.Scenarios);
    }

    [Fact]
    public void Cin_MatchesTheOfficialFormat_AndNamesTheComune_AndSaysTest()
    {
        var cin = DemoCin.ForIstat("058091", 7);

        Assert.Equal("IT058091C2TEST07", cin);
        Assert.True(CinFormat.IsValid(cin));
        Assert.Equal("058091", CinFormat.GetIstatComuneCode(cin));
        Assert.Contains("TEST", cin, StringComparison.Ordinal);
    }

    [Fact]
    public void PropertyOwners_FiscalCodeAndIban_PassTheRulesOfTheOwnerRegistry_AndTheAddressIsATestOne()
    {
        foreach (var owner in DemoShowcaseCatalog.PropertyOwners)
        {
            Assert.True(
                OwnerFieldRules.IsValidFiscalId(OwnerFieldRules.NormalizeFiscalCode(owner.FiscalCode), owner.TaxResidenceCountry),
                $"{owner.Key}: the fiscal code fails its check character");
            Assert.True(OwnerFieldRules.IsValidIban(OwnerFieldRules.NormalizeIban(owner.Iban)), $"{owner.Key}: the IBAN fails its checksum");
            Assert.EndsWith("@example.com", owner.Email, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ChannelCommissionRules_AreValidRulesOfPortals()
    {
        var rules = DemoShowcaseCatalog.ChannelCommissionRules;
        Assert.NotEmpty(rules);
        Assert.Equal(rules.Count, rules.Select(r => r.Key).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(rules.Count, rules.Select(r => (r.Channel, r.ValidFrom)).Distinct().Count());
        Assert.All(rules, r =>
        {
            Assert.True(FiscalCopy.IsOtaBookingSource(r.Channel), $"{r.Key}: not a portal");
            Assert.InRange(r.Percent, 0m, 100m);
            Assert.Equal(decimal.Round(r.Percent, 2), r.Percent);
            Assert.True(Enum.IsDefined(r.Base));
            Assert.Equal(DemoShowcaseCatalog.Scenario.OwnerChannelCommission, r.Scenario);
        });
    }

    [Fact]
    public void Document_IsARealPdf_AndSaysItIsTestData()
    {
        var pdf = DemoDocumentPdf.Create("CERTIFICATO CIN DI TEST", DemoDocumentPdf.Marker + " CasaZen");
        var text = System.Text.Encoding.ASCII.GetString(pdf);

        Assert.StartsWith("%PDF", text, StringComparison.Ordinal);
        Assert.Contains("%%EOF", text, StringComparison.Ordinal);
        Assert.Contains(DemoDocumentPdf.Marker, text, StringComparison.Ordinal);
    }

    [Fact]
    public void SafetyChecklist_SatisfiesTheActivationRules()
    {
        var checklist = new PropertySafetyChecklist { OrgId = Guid.NewGuid(), PropertyId = Guid.NewGuid() };
        DemoSafetyChecklist.Apply(checklist, new DateTime(2026, 10, 12, 8, 0, 0, DateTimeKind.Utc));
        foreach (var item in DemoSafetyChecklist.Items(checklist.OrgId, new DateOnly(2026, 10, 12)))
        {
            item.ChecklistId = checklist.Id;
            checklist.Items.Add(item);
        }

        var evaluation = SafetyChecklistRules.Evaluate(checklist);

        Assert.True(evaluation.IsComplete);
        Assert.Empty(evaluation.Blockers);
    }

    [Fact]
    public void RequiredDocuments_FollowTheRegion()
    {
        var configured = new ComplianceOptions().RequiredDocuments;

        Assert.Contains(DocumentType.Ape, DemoRequiredDocuments.ForRegion(configured, "LOM"));
        Assert.Contains(DocumentType.PropertyLicense, DemoRequiredDocuments.ForRegion(configured, "laz"));
        Assert.Equal([DocumentType.CinCertificate], DemoRequiredDocuments.ForRegion(configured, "TOS"));
    }

    [Fact]
    public void TodayArrival_IsConfirmedOnTheResetDay_WithGuestDataToComplete()
    {
        var house = Assert.Single(DemoShowcaseCatalog.Properties,
            p => p.Bookings.Any(b => b.Scenario == DemoShowcaseCatalog.Scenario.TodayArrivalNeedsCheckIn));
        var stay = Assert.Single(house.Bookings, b => b.Scenario == DemoShowcaseCatalog.Scenario.TodayArrivalNeedsCheckIn);

        Assert.Equal(0, stay.CheckInOffsetDays);
        Assert.Equal(BookingStatus.Confirmed, stay.Status);
        Assert.Contains(stay.Guests!, guest => guest.BirthPlaceMissing);
        Assert.DoesNotContain(house.Bookings, other => other != stay && other.Status != BookingStatus.Cancelled
            && other.CheckInOffsetDays < stay.Nights && other.CheckInOffsetDays + other.Nights > 0);
    }

    [Fact]
    public void Catalog_SupplierCoverageAreas_OneSupplierForAllOfToscanaAndOneWithin20KmOfMilano()
    {
        var suppliers = DemoShowcaseCatalog.Suppliers.Where(s => s.Scenario == DemoShowcaseCatalog.Scenario.SupplierCoverageAreas).ToList();

        var regions = suppliers.SelectMany(s => s.CoverageRegions ?? []).Select(code => ItalianRegions.FindByIstatCode(code)?.Name);
        Assert.Contains("Toscana", regions);
        Assert.Contains("Lombardia", regions);
        var milano = Assert.Single(suppliers, s => s.CoverageRadius is not null);
        Assert.Equal(new SupplierRadiusArea("015146", 20), milano.CoverageRadius);
        Assert.All(suppliers, s => Assert.EndsWith("@example.com", s.Email, StringComparison.Ordinal));
        Assert.All(suppliers, s => Assert.Contains("TEST", s.Name, StringComparison.Ordinal));
    }

    [Fact]
    public void MarketingStudioAssets_AreValidForTheirChannelAndObviouslyTest()
    {
        Assert.NotEmpty(DemoShowcaseCatalog.MarketingStudioAssets);
        Assert.Contains(DemoShowcaseCatalog.MarketingStudioAssets, a => Casazen.Core.Marketing.MarketingChannels.IsEmail(a.Channel));
        Assert.Contains(DemoShowcaseCatalog.MarketingStudioAssets, a => Casazen.Core.Marketing.MarketingChannels.IsSocial(a.Channel) && a.Post is not null);
        Assert.Contains(DemoShowcaseCatalog.MarketingStudioAssets, a => a.SegmentKey is null);
        Assert.All(DemoShowcaseCatalog.MarketingStudioAssets, asset =>
        {
            if (asset.PropertyKey is null)
                Assert.Equal(Casazen.Core.Marketing.MarketingSubjectKinds.Brand, asset.SubjectKind);
            else
                Assert.Contains(DemoShowcaseCatalog.Properties, p => p.Key == asset.PropertyKey);
            if (asset.SegmentKey is null)
                Assert.False(Casazen.Core.Marketing.MarketingChannels.IsEmail(asset.Channel));
            else
                Assert.Contains(DemoShowcaseCatalog.GuestSegments, s => s.Key == asset.SegmentKey);
            Assert.Contains("TEST", asset.Subject, StringComparison.Ordinal);
            Assert.Contains("TEST", asset.Content.Body, StringComparison.Ordinal);
            Assert.Empty(asset.Content.Media);
            Assert.NotEmpty(asset.History);
            Assert.Equal("ai", asset.History[0].Source);
            Assert.Null(Casazen.Core.Marketing.MarketingChannelRules.Validate(asset.Channel, asset.Subject,
                Casazen.Core.Marketing.MarketingChannelRules.Normalize(asset.Content), _ => false));
        });
    }

    [Fact]
    public void MarketingStudioAssets_IncludeAnEventPostAboutNoHouse()
    {
        var brand = Assert.Single(DemoShowcaseCatalog.MarketingStudioAssets, a => a.SubjectKind == Casazen.Core.Marketing.MarketingSubjectKinds.Brand);

        Assert.Null(brand.PropertyKey);
        Assert.Equal(DemoShowcaseCatalog.Scenario.MarketingStudioBrand, brand.Scenario);
        Assert.True(Casazen.Core.Marketing.MarketingChannels.IsSocial(brand.Channel));
        Assert.Null(brand.Post);
        Assert.False(brand.SubmittedForApproval);
        Assert.Contains(DemoShowcaseCatalog.Scenario.MarketingStudioBrand, DemoShowcaseCatalog.Scenarios);
        Assert.DoesNotContain(DemoShowcaseCatalog.Properties, p => brand.Content.Body.Contains(p.Name, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void MarketingStudioAssets_SubmittedForApproval_AreEmailsWithAGroup_SoTheQueueOpensThemInTheStudio()
    {
        var submitted = DemoShowcaseCatalog.MarketingStudioAssets.Where(a => a.SubmittedForApproval).ToList();
        var email = Assert.Single(submitted);
        Assert.Equal(DemoShowcaseCatalog.Scenario.CampaignPendingApproval, email.Scenario);
        Assert.True(Casazen.Core.Marketing.MarketingChannels.IsEmail(email.Channel));
        Assert.NotNull(email.SegmentKey);
        Assert.Null(email.Post);
        Assert.True(email.Subject.Length <= ApprovalQueueRules.CampaignSubjectMaxLength);
        Assert.DoesNotContain('\n', email.Subject);
    }

    [Fact]
    public void GuestSegments_SurviveTheRoundTripTheServiceUses()
    {
        var evaluator = new ConditionEvaluator(Microsoft.Extensions.Logging.Abstractions.NullLogger<ConditionEvaluator>.Instance);
        var segment = Assert.Single(DemoShowcaseCatalog.GuestSegments);

        var read = JsonSerializer.Deserialize<Condition>(JsonSerializer.Serialize(segment.Condition))!;

        var rule = Assert.Single(Assert.Single(read.Groups).Rules);
        Assert.Equal(("stage", "in"), (rule.FieldId, rule.Operator));
        Assert.Equal(["returning", "loyal"], ((JsonElement)rule.Value!).EnumerateArray().Select(v => v.GetString()));
        Assert.True(MarketingSegmentRules.IsValid(read, evaluator));
        Assert.Empty(MarketingSegmentRules.PropertyReferences(read));
        var profile = new GuestCrmProfile();
        Assert.True(MarketingSegmentRules.Matches(rule, profile, DateTime.UtcNow, "loyal"));
        Assert.False(MarketingSegmentRules.Matches(rule, profile, DateTime.UtcNow, "first"));
        Assert.Contains("DEMO", segment.Name, StringComparison.Ordinal);
        Assert.True(segment.Name.Length <= GuestSegment.NameMaxLength);
    }

    [Fact]
    public void Campaigns_PointAtACatalogSegmentAndHouse_AndTheirDatesMatchTheStatus()
    {
        var campaigns = DemoShowcaseCatalog.Campaigns;
        Assert.Equal([CampaignStatus.Draft, CampaignStatus.Approved, CampaignStatus.Sent], campaigns.Select(c => c.Status));
        Assert.Equal(campaigns.Count, campaigns.Select(c => c.Key).Distinct(StringComparer.Ordinal).Count());
        Assert.All(campaigns, campaign =>
        {
            Assert.Contains(DemoShowcaseCatalog.GuestSegments, s => s.Key == campaign.SegmentKey);
            Assert.Contains(DemoShowcaseCatalog.Properties, p => p.Key == campaign.PropertyKey);
            Assert.Contains("TEST", campaign.Subject, StringComparison.Ordinal);
            Assert.Contains("TEST", campaign.Body, StringComparison.Ordinal);
            Assert.True(campaign.Subject.Length <= 200);
            Assert.True(campaign.CreatedOffsetDays < 0);
            if (campaign.Status == CampaignStatus.Sent)
            {
                Assert.NotNull(campaign.ScheduledOffsetDays);
                Assert.NotNull(campaign.SentOffsetDays);
                Assert.True(campaign.SentOffsetDays <= 0);
                Assert.True(campaign.ScheduledOffsetDays <= campaign.SentOffsetDays);
                Assert.True(campaign.CreatedOffsetDays <= campaign.ScheduledOffsetDays);
                Assert.True(campaign.SentCount > 0);
            }
            else
            {
                Assert.Null(campaign.ScheduledOffsetDays);
                Assert.Null(campaign.SentOffsetDays);
                Assert.Equal((0, 0), (campaign.SentCount, campaign.ErrorCount));
            }
        });
    }

    [Fact]
    public void MarketingStudioAssets_HistoryIsAValidSequenceOfVersions()
    {
        string[] sources = [MarketingStudio.RevisionSources.Generated, MarketingStudio.RevisionSources.Refined, MarketingStudio.RevisionSources.Manual];
        Assert.Contains(DemoShowcaseCatalog.MarketingStudioAssets, a => a.History.Count >= 3);
        Assert.All(DemoShowcaseCatalog.MarketingStudioAssets, asset =>
        {
            var versions = asset.History
                .Select(v => (Subject: (v.Subject ?? asset.Subject).Trim(), Creative: Casazen.Core.Marketing.MarketingChannelRules.Normalize(v.Content ?? asset.Content)))
                .ToList();
            Assert.All(asset.History, v => Assert.Contains(v.Source, sources));
            Assert.All(asset.History, v => Assert.True(v.Instruction is null || v.Instruction.Length <= Casazen.Core.Marketing.MarketingChannelRules.InstructionMax));
            Assert.All(versions, v =>
            {
                Assert.Null(Casazen.Core.Marketing.MarketingChannelRules.Validate(asset.Channel, v.Subject, v.Creative, _ => false));
                Assert.Contains("TEST", v.Subject + v.Creative.Body, StringComparison.Ordinal);
            });
            Assert.Equal(
                (asset.Subject, JsonSerializer.Serialize(Casazen.Core.Marketing.MarketingChannelRules.Normalize(asset.Content))),
                (versions[^1].Subject, JsonSerializer.Serialize(versions[^1].Creative)));
            for (var i = 1; i < versions.Count; i++)
                Assert.NotEqual(
                    (versions[i - 1].Subject, JsonSerializer.Serialize(versions[i - 1].Creative)),
                    (versions[i].Subject, JsonSerializer.Serialize(versions[i].Creative)));

            if (asset.Post is null)
            {
                Assert.Null(asset.PostInDays);
            }
            else
            {
                Assert.True(Casazen.Core.Marketing.MarketingChannels.IsSocial(asset.Channel));
                Assert.Equal(SocialPostStatus.Scheduled, asset.Post);
                Assert.InRange(asset.PostInDays ?? 0, 1, 180);
            }
        });
    }

    [Fact]
    public void Catalog_SupplierDelegatedAccess_ATrustedSupplierTheAgencyWorksFor()
    {
        var supplier = Assert.Single(DemoShowcaseCatalog.Suppliers, s => s.Scenario == DemoShowcaseCatalog.Scenario.SupplierDelegatedAccess);

        Assert.True(supplier.IsTrusted);
        Assert.True(supplier.DelegatedAccess);
        Assert.EndsWith("@example.com", supplier.Email, StringComparison.Ordinal);
        Assert.Contains("TEST", supplier.Name, StringComparison.Ordinal);
        Assert.All(DemoShowcaseCatalog.Suppliers.Where(s => s.DelegatedAccess), s => Assert.True(s.IsTrusted, s.Key));
    }

    [Fact]
    public void Catalog_CoversEveryScenario_WithUniqueKeys()
    {
        var keys = DemoShowcaseCatalog.Properties.Select(p => p.Key).ToList();
        Assert.Equal(keys.Count, keys.Distinct(StringComparer.Ordinal).Count());

        var covered = DemoShowcaseCatalog.Properties
            .SelectMany(p => p.Scenarios.Concat(p.Bookings.Select(b => b.Scenario)))
            .Concat(DemoShowcaseCatalog.WorkspaceChoices.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.SearchVisibility.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.StayOperationsExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.ArrivalAccessExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.GuestExtraPaymentExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.GuestExtraRequestExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.PlannerIdentityExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.BookingNoteExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.OwnerBookingNetExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.StayTermsExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.FiscalLineExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.BookingChargeExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.OwnerNetAdjustmentExamples.Select(example => example.Scenario))
            .Append(DemoShowcaseCatalog.InboxCountsExample.Scenario)
            .Concat(DemoShowcaseCatalog.DashboardMoneyExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.PaymentReminderExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.GuestSlotExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.GuestSlotAlloggiatiExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.BookingRowToCollectExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.PaymentVoidExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.NotificationCenterExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.CompliancePlaceExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.SupplierStayCountExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.BookingMoveExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.ManagementAgentRequests.Select(request => request.Scenario))
            .Concat(DemoShowcaseCatalog.AgentScenarios)
            .Concat(DemoShowcaseCatalog.StayJourneyBookingExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.StayTaskExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.CheckinQueueExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.AccessFieldExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.GuestExtraCartExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.GuestExtraDefaultTimeExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.HostInvites.Select(i => i.Scenario))
            .Concat(DemoShowcaseCatalog.PropertyOwners.Select(o => o.Scenario))
            .Concat(DemoShowcaseCatalog.PropertyOwnerships.Select(o => o.Scenario))
            .Concat(DemoShowcaseCatalog.GuestSegments.Select(s => s.Scenario))
            .Concat(DemoShowcaseCatalog.Campaigns.Select(c => c.Scenario))
            .Concat(DemoShowcaseCatalog.MarketingStudioAssets.Select(a => a.Scenario))
            .Concat(DemoShowcaseCatalog.AgencyInvoices.Select(inv => inv.Scenario))
            .Concat(DemoShowcaseCatalog.StaffMembers.Select(staff => staff.Scenario))
            .Concat(DemoShowcaseCatalog.Suppliers.Select(sup => sup.Scenario))
            .Concat(DemoShowcaseCatalog.SupplierCalendarReads.Select(read => read.Scenario))
            .Concat(DemoShowcaseCatalog.CheckIns.Select(ci => ci.Scenario))
            .Concat(DemoShowcaseCatalog.IdentityRegisterExamples.Select(entry => entry.Scenario))
            .Concat(DemoShowcaseCatalog.PendingVerifications.Select(verification => verification.Scenario))
            .Concat(DemoShowcaseCatalog.AlloggiatiReports.Select(ar => ar.Scenario))
            .Concat(DemoShowcaseCatalog.Statements.Select(st => st.Scenario))
            .Concat(DemoShowcaseCatalog.WithholdingSummaries.Select(wh => wh.Scenario))
            .Concat(DemoShowcaseCatalog.F24Records.Select(f24 => f24.Scenario))
            .Concat(DemoShowcaseCatalog.WireBatches.Select(wb => wb.Scenario))
            .Concat(DemoShowcaseCatalog.Routines.Select(rt => rt.Scenario))
            .Concat(DemoShowcaseCatalog.PopupAlerts.Select(alert => alert.Scenario))
            .Concat(DemoShowcaseCatalog.WizardDrafts.Select(wd => wd.Scenario))
            .Concat(DemoShowcaseCatalog.TouristTaxRemittances.Select(tt => tt.Scenario))
            .Concat(DemoShowcaseCatalog.MarketplacePartners.Select(partner => partner.Scenario))
            .Concat(DemoShowcaseCatalog.MarketplaceActivations.Select(activation => activation.Scenario))
            .Append(DemoShowcaseCatalog.WhatsAppExample.Scenario)
            .Concat(DemoShowcaseCatalog.MessageThreads.Select(thread => thread.Scenario))
            .Concat(DemoShowcaseCatalog.Reviews.Select(review => review.Scenario))
            .Concat(DemoShowcaseCatalog.HostMessageTemplates.Select(template => template.Scenario))
            .Concat(DemoShowcaseCatalog.ScheduledMessages.Select(message => message.Scenario))
            .Concat(DemoShowcaseCatalog.FiscalIssuerProfiles.Select(profile => profile.Scenario))
            .Concat(DemoShowcaseCatalog.TouristTaxChannelRules.Select(rule => rule.Scenario))
            .Concat(DemoShowcaseCatalog.WelcomeLinks.Select(link => link.Scenario))
            .Concat(DemoShowcaseCatalog.ImportedContacts.Select(contact => contact.Scenario))
            .Concat(DemoShowcaseCatalog.WelcomeLeads.Select(lead => lead.Scenario))
            .Concat(DemoShowcaseCatalog.OnboardingActivations.Select(activation => activation.Scenario))
            .Concat(DemoShowcaseCatalog.OctoratePreparationExamples.Select(preparation => preparation.Scenario))
            .Concat(DemoShowcaseCatalog.LeaseMaintenanceExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.RentLedgerComponentExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.CondominiumCoreExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.TenantCondominiumSettlementExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.TenantExpenseProposalExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.CondominiumHistoricalImportExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.AdministratorStatementPdfExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.FiscalDocumentExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.SwissFiscalDocumentExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.OwnerIssuerDocumentExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.SdiRejectedInvoiceExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.SdiChannelExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.PaidInvoices.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.SupplierInvoicingExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.PlatformInvoices.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.PlatformChargeInvoiceExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.SubscriptionPaymentExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.DesignPartnerExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.StaffWorkspaces.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.StaffChecks.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.WorkspaceAddons.Select(_ => DemoShowcaseCatalog.Scenario.WorkspaceAddons))
            .Concat(DemoShowcaseCatalog.SubscriptionHistory.Select(_ => DemoShowcaseCatalog.Scenario.SubscriptionHistory))
            .Concat(DemoShowcaseCatalog.WorkspacePlans.Select(_ => DemoShowcaseCatalog.Scenario.WorkspacePlans))
            .Concat(DemoShowcaseCatalog.ServiceGuaranteeExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.ServiceWorkProofExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.ServiceRequestWithoutPropertyExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.PropertyGeneralDetailsExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.MarketplaceQuoteRequestExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.MarketplaceSupplierFactsExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.ServiceRequestPhotosExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.InterventionPayerExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.PaymentReceivableExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.DirectBookingDepositExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.OwnDomainSurfacesExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.DashboardCleaningAssignExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.OwnerMonthlyStatementExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.DashboardPlannerExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.HostTaskAutomationExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.TouristTaxRefundExamples.Select(example => example.Scenario))
            .Append(DemoShowcaseCatalog.PropertyStartingValuesExample.Scenario)
            .Append(DemoShowcaseCatalog.RevenueStrategyExample.Scenario)
            .Concat(DemoShowcaseCatalog.BookingLabelExamples.Select(example => example.Scenario))
            .Append(DemoShowcaseCatalog.OwnerPortalVisibilityExample.Scenario)
            .Concat(DemoShowcaseCatalog.CleaningMoveExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.OwnerQuestionExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.RoutineInstructionExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.RoutineRequestExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.ReportStays.Select(stay => stay.Scenario))
            .Concat(DemoShowcaseCatalog.GuestGroupFilterExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.AgencyLateArrivalExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.ReceiptCheckExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.IstatMonthExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.PrepaidServiceBookingExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.ServiceDisputeExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.SelfBillingExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.SelfBillingCorrectionExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.SelfBillingClosedExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.OnSiteGuaranteeExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.OnSiteRequestExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.PaymentLedgerExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.PlanCatalogV38Examples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.OwnerListShareExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.PaymentLedgerTotalExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.OrgOverviewDetailExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.MemberLastAccessExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.OwnerPortalSummaryExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.OwnerOwnStayExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.OwnerDocumentReadExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.SupplierSearchExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.SupplierSettingsChangeExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.StaffLongRentInternalExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.StaffSecretDateExamples.Select(example => example.Scenario))
            .Append(DemoShowcaseCatalog.StaffNavCountsExample.Scenario)
            .Append(DemoShowcaseCatalog.StaffPanelDataExample.ScenarioId)
            .Append(DemoShowcaseCatalog.StaffCrmExample.ScenarioId)
            .Append(DemoShowcaseCatalog.StaffSupplierCrmExample.ScenarioId)
            .Concat(DemoShowcaseCatalog.StaffDashboardExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.ChannelCommissionRules.Select(rule => rule.Scenario))
            .Concat(DemoShowcaseCatalog.CleaningSetups.Select(setup => setup.Scenario))
            .Concat(DemoShowcaseCatalog.OwnerUnitsExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.CompanyTenantExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.CleaningRechargeExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.CleaningVatExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.PayoutFactsExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.OwnerSettlementExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.YearEndExportExamples.Select(example => example.Scenario))
            .Append(DemoShowcaseCatalog.ReportYear.Scenario)
            .Concat(DemoShowcaseCatalog.HostAutomationExamples.Select(example => example.Scenario))
            .Concat(DemoShowcaseCatalog.Ross1000Days.Select(example => example.Scenario))
            .ToHashSet(StringComparer.Ordinal);

        Assert.All(DemoShowcaseCatalog.Scenarios, scenario => Assert.Contains(scenario, covered));
        Assert.Contains(DemoShowcaseCatalog.Properties, p => p.Publish);
        Assert.Contains(DemoShowcaseCatalog.Properties, p => p.Key == DemoShowcaseCatalog.DraftKey && !p.Publish);
        // Every Italian house has the six digits of its ISTAT comune; the one Swiss flat (Scenario.SwissGuestRegistration) has none, as a Swiss property never has an Italian comune.
        Assert.All(DemoShowcaseCatalog.Properties.Where(p => p.Swiss is null), p => Assert.Equal(6, p.Place.IstatCode.Length));
        Assert.All(DemoShowcaseCatalog.Properties.Where(p => p.Swiss is not null), p => Assert.Equal((string.Empty, string.Empty), (p.Place.IstatCode, p.Place.RegionCode)));
    }

    [Fact]
    public void SwissGuestRegistration_TheDemoHasOneSwissFlat_WithAStayOfYesterdayWhoseAdultsCarryTheSwissFile()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.SwissGuestRegistration, DemoShowcaseCatalog.Scenarios);
        var flat = Assert.Single(DemoShowcaseCatalog.Properties, p => p.Swiss is not null);
        Assert.Equal(DemoShowcaseCatalog.SwissFlatKey, flat.Key);
        Assert.Contains(DemoShowcaseCatalog.Scenario.SwissGuestRegistration, flat.Scenarios);
        var incomplete = Assert.Single(flat.Bookings, b => b.Scenario == DemoShowcaseCatalog.Scenario.CheckInFollowUp);
        Assert.Equal(2, incomplete.CheckInOffsetDays);
        Assert.Null(incomplete.Guests);
        Assert.Equal((RentalMode.Short, true), (flat.Mode, flat.Publish));
        Assert.Equal(("Lugano", "6900"), (flat.Place.City, flat.Place.PostalCode));
        Assert.Null(flat.Cadastral);

        var structure = flat.Swiss!.TicinoStructureId;
        Assert.Equal(DemoShowcaseCatalog.SwissFlatStructureId, structure);
        Assert.True(TicinoStructureId.IsValid(structure));
        Assert.Equal(structure, TicinoStructureId.Normalize(structure));
        Assert.Contains("TEST", structure, StringComparison.Ordinal);

        var stay = Assert.Single(flat.Bookings, b => b.Scenario == DemoShowcaseCatalog.Scenario.SwissGuestRegistration);
        Assert.Equal(DemoShowcaseCatalog.Scenario.SwissGuestRegistration, stay.Scenario);
        Assert.Equal((BookingStatus.Confirmed, -1, BookingSource.Direct, PaymentOption.OnSite), (stay.Status, stay.CheckInOffsetDays, stay.Source, stay.PaymentOption));
        Assert.EndsWith("@example.com", stay.Email, StringComparison.Ordinal);
        Assert.False(stay.NoShow);
        Assert.Null(stay.Ota);
        Assert.Null(stay.Compliance);

        var guests = Assert.IsAssignableFrom<IReadOnlyList<DemoStayGuestTemplate>>(stay.Guests);
        Assert.Equal([StayGuestType.HeadOfFamily, StayGuestType.FamilyMember], guests.Select(g => g.Type));
        Assert.Empty(AlloggiatiRecordRules.CompositionErrors(guests.Select(g => g.Type).ToList()));
        Assert.All(guests, g =>
        {
            Assert.True(g.AgeAtCheckIn >= TicinoPoliceFile.AdultAge);
            var swiss = Assert.IsType<DemoSwissGuestTemplate>(g.Swiss);
            Assert.Contains("TEST", swiss.DocumentNumber, StringComparison.Ordinal);
            Assert.False(string.IsNullOrWhiteSpace(swiss.DocumentIssuePlaceName));
            Assert.Equal(("Bahnhofstrasse 12", "8001", "Zürich", "Svizzera"), (swiss.Home.Street, swiss.Home.PostalCode, swiss.Home.City, swiss.Home.CountryName));
            Assert.NotNull(TicinoCountryCodes.FromCheckIn(null, swiss.CitizenshipName));
            Assert.NotNull(TicinoCountryCodes.FromCheckIn(null, swiss.BirthCountryName));
            Assert.Equal("CHE", TicinoCountryCodes.FromCheckIn(null, swiss.Home.CountryName));
        });
        Assert.Equal("CHE", TicinoCountryCodes.FromCheckIn(null, guests[0].Swiss!.CitizenshipName));
        Assert.Equal(GuestDocumentType.IdentityCard, guests[0].Swiss!.DocumentType);
        Assert.NotEqual("CHE", TicinoCountryCodes.FromCheckIn(null, guests[1].Swiss!.CitizenshipName));
        Assert.Equal(GuestDocumentType.Passport, guests[1].Swiss!.DocumentType);

        Assert.DoesNotContain(DemoShowcaseCatalog.CheckIns, c => c.PropertyKey == flat.Key || c.BookingKey == stay.Key);

        // The two older flats of Ticino are not touched: Italian-model properties with the invented ISTAT codes, for the agency scenario only.
        foreach (var key in new[] { "villa-lugano", "chalet-locarno" })
        {
            var older = Assert.Single(DemoShowcaseCatalog.Properties, p => p.Key == key);
            Assert.Null(older.Swiss);
            Assert.Equal([DemoShowcaseCatalog.Scenario.AgencyPropertiesCrossRegion], older.Scenarios);
            Assert.StartsWith("9999", older.Place.IstatCode, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Routines_TheDemoRoutines_AreRoutinesTheApiWouldSave_AndSayDemoOrTest()
    {
        var routines = DemoShowcaseCatalog.Routines;
        var flags = new TestFeatureFlags();

        Assert.Equal(routines.Count, routines.Select(r => r.Key).Distinct(StringComparer.Ordinal).Count());
        Assert.All(routines, routine =>
        {
            Assert.InRange(routine.Name.Length, 1, RoutineLimits.MaxNameLength);
            Assert.True(routine.Name.Contains("DEMO", StringComparison.Ordinal) || routine.Name.Contains("TEST", StringComparison.Ordinal), $"{routine.Key}: the name says neither DEMO nor TEST");
            if (routine.Scenario == DemoShowcaseCatalog.Scenario.CleaningAtCheckout)
            {
                Assert.Equal(RoutineEventType.CheckinOccurred, routine.EventType);
                Assert.Equal("{}", DemoEnvironmentService.BuildShowcaseRoutine(Guid.NewGuid(), routine).EventConfig);
            }
            else
            {
                Assert.Contains(routine.EventType, TimeTrigger.StayKinds.Keys);
            }
            Assert.InRange(routine.DaysBefore, 0, RoutineLimits.MaxEventConfigMember);
            Assert.InRange(routine.Actions.Count, 1, RoutineLimits.MaxActions);
            foreach (var action in routine.Actions)
            {
                Assert.True(
                    RoutineAction.TryParseList($$"""[{"type":"{{action.Type}}","config":{{action.ConfigJson}}}]""", out var parsed),
                    $"{routine.Key}: {action.Type} is not an action the engine reads");
                Assert.True(RoutineActionRules.IsValidConfig(Assert.Single(parsed)), $"{routine.Key}: the configuration of {action.Type} would be refused");
            }

            if (!routine.IsTestMode)
                Assert.All(routine.Actions, action => Assert.True(RoutineActionCatalog.IsAvailable(action.Type, flags), $"{routine.Key}: {action.Type} cannot run, so it cannot be active"));
        });

        // A reminder of the demo never raises a «To do» by itself on an invented stay: it only says what it would do, or it is off.
        Assert.All(routines.Where(r => r.Actions.Any(a => a.Type == RoutineActionType.CreateActivity)),
            reminder => Assert.True(reminder.IsTestMode || !reminder.Active));

        var test = Assert.Single(routines, r => r.Scenario == DemoShowcaseCatalog.Scenario.RoutineTestMode);
        Assert.True(test.IsTestMode);
        Assert.Contains(RoutineActionType.Wait, test.Actions.Select(a => a.Type));
        Assert.Contains(DemoShowcaseCatalog.Scenario.RoutineActive, DemoShowcaseCatalog.Scenarios);
        Assert.Contains(DemoShowcaseCatalog.Scenario.RoutineTestMode, DemoShowcaseCatalog.Scenarios);

        var review = Assert.Single(routines, r => r.Scenario == DemoShowcaseCatalog.Scenario.RoutineReviewRequest);
        Assert.True(review.IsTestMode);
        Assert.Equal((RoutineEventType.AfterCheckout, 1), (review.EventType, review.DaysBefore));
        Assert.Equal([RoutineActionType.RequestReview], review.Actions.Select(a => a.Type));
        Assert.Contains(DemoShowcaseCatalog.Scenario.RoutineReviewRequest, DemoShowcaseCatalog.Scenarios);
    }

    [Fact]
    public async Task PausedLinenCheck_SimulatesLongAndShortShowcaseStays_WithoutOpeningAnyWork()
    {
        var template = Assert.Single(DemoShowcaseCatalog.Routines, r => r.Scenario == DemoShowcaseCatalog.Scenario.RoutinePausedLinenCheck);
        var orgId = Guid.NewGuid();
        var routine = DemoEnvironmentService.BuildShowcaseRoutine(orgId, template);
        Assert.False(routine.Active);
        Assert.True(routine.TestMode);
        Assert.Equal(RoutineEventType.AfterCheckout, routine.EventType);

        var rig = new RoutineRig();
        await using var db = rig.NewDb();
        db.Orgs.Add(CommercialTestWorkspace.Activate(new OrgEntity { Id = orgId, Slug = "linen-test" }, CommercialAddon.Ai));
        db.Routines.Add(routine);
        await db.SaveChangesAsync();

        var stays = DemoShowcaseCatalog.Properties.SelectMany(p => p.Bookings).Where(b => b.Status == BookingStatus.Confirmed);
        var today = RomeCalendar.DateInRome(RoutineRig.Now.UtcDateTime);
        foreach (var nights in new[] { 2, 4 })
        {
            var stay = stays.First(b => b.Nights == nights);
            var arrival = today.AddDays(stay.CheckInOffsetDays).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
            var booking = await rig.SeedBookingAsync(orgId, stay.Source, stay.Status, checkIn: arrival, checkOut: arrival.AddDays(stay.Nights));
            var payload = RoutineRig.PayloadOf(booking);
            await rig.TriggerAsync(orgId, routine.EventType, payload);
            var result = await rig.Service(db).SimulateAsync(orgId, routine.Id, payload);
            Assert.Equal(nights == 4, result.ConditionsMatched);
            Assert.Equal(nights == 4, result.WouldExecute);
            Assert.Equal(RoutineActionType.CreateActivity, Assert.Single(result.Actions).Type);
        }

        Assert.Empty(await rig.ExecutionsAsync());
        Assert.Empty(await db.InternalActivities.ToListAsync());
        Assert.Empty(rig.Scheduled);
    }

    [Fact]
    public void CleaningAtCheckout_TheDemoHasTheReadyRoutine_AndOnlySupplierSetups()
    {
        var routine = Assert.Single(DemoShowcaseCatalog.Routines, r => r.Scenario == DemoShowcaseCatalog.Scenario.CleaningAtCheckout);
        Assert.Equal((RoutineEventType.CheckinOccurred, 0, false), (routine.EventType, routine.DaysBefore, routine.IsTestMode));
        Assert.Equal([RoutineActionType.CreateCleaningRequest], routine.Actions.Select(a => a.Type));
        Assert.Contains("DEMO", routine.Name, StringComparison.Ordinal);

        var setups = DemoShowcaseCatalog.CleaningSetups;
        Assert.Equal(setups.Count, setups.Select(s => s.Key).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(setups.Count, setups.Select(s => s.PropertyKey).Distinct(StringComparer.Ordinal).Count());
        Assert.Contains(setups, s => s.Kind == PropertyCleanerKind.Supplier);
        Assert.DoesNotContain(setups, s => s.Kind == PropertyCleanerKind.Staff);
        Assert.All(setups, setup =>
        {
            var property = Assert.Single(DemoShowcaseCatalog.Properties, p => p.Key == setup.PropertyKey);
            Assert.Equal(RentalMode.Short, property.Mode);
            Assert.Equal(DemoShowcaseCatalog.Scenario.CleaningAtCheckout, setup.Scenario);
            Assert.True(ServiceRequestPricing.IsValidAmount(setup.PriceCents), $"{setup.Key}: the price is not an amount of a request");
            Assert.True(setup.StartTime is null || setup.StartTime.Value.Ticks % TimeSpan.TicksPerMinute == 0, $"{setup.Key}: the start is not in whole minutes");
            Assert.True(
                setup.DurationMinutes is null or >= SupplierServiceCatalogLimits.MinDurationMinutes and <= SupplierServiceCatalogLimits.MaxDurationMinutes,
                $"{setup.Key}: the duration is out of range");
            Assert.Equal(PropertyCleanerKind.Supplier, setup.Kind);
            var supplier = Assert.Single(DemoShowcaseCatalog.Suppliers, s => s.Key == setup.SupplierKey);
            Assert.True(supplier.IsTrusted);
            Assert.True(supplier.AutoAcceptRegulars, $"{setup.Key}: the demo cleaning should show a trusted supplier that takes it at once");
            Assert.Null(setup.StaffKey);
        });
    }

    /// <summary>
    /// E21/F01/US01/T01 (NF-44): the demo has a house in a region the ISTAT region table seeds «da verificare» (the Villa del Lago, in Como, Lombardia), so the coverage of
    /// the property answers a region the channel manager is not verified to cover: coverage unknown, never covered. The table is platform data: the showcase writes no row of it.
    /// </summary>
    [Fact]
    public void IstatRegionCoverage_TheDemoHasAHouseInASeededRegion_ThatIsToVerify()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.IstatRegionCoverage, DemoShowcaseCatalog.Scenarios);
        var house = Assert.Single(DemoShowcaseCatalog.Properties, p => p.Scenarios.Contains(DemoShowcaseCatalog.Scenario.IstatRegionCoverage));
        Assert.Equal(RentalMode.Short, house.Mode);

        var region = ItalianRegions.FindByCode(house.Place.RegionCode);
        Assert.NotNull(region);
        var row = Assert.Single(IstatRegionRuleSeed.Build(), r => r.RegionIstatCode == region.IstatCode && r.ProvinceCode is null);
        Assert.Equal(IstatCoverage.Unknown, row.OctorateCoverage);
        Assert.Null(row.VerifiedAt);
    }

    [Fact]
    public void Routines_TheMarkerOfTheDemoRoutines_IsTheNameOfTheEntity()
    {
        Assert.Equal(nameof(Routine), TestDataEntities.Routine);
    }

    /// <summary>
    /// NF-61, NF-64 (E05/F02/US01/T01): the hub of messages has a demo conversation in each of its three shapes (a direct stay that waits for an
    /// answer, a conversation of Airbnb about a booking, a request of Booking.com with no booking), each about a house and a stay that exist in the
    /// catalog, the direct one on a booking the public checkout makes, the one of a channel on a booking that came from a channel; invented words that
    /// say TEST, the guests of the stays at example.com. The template names no connection to a channel manager: they are rows of the hub only.
    /// </summary>
    [Fact]
    public void MessageHub_TheDemoHasADirectConversation_ABookingOfAChannel_AndARequest_AllSayingTest()
    {
        var threads = DemoShowcaseCatalog.MessageThreads;
        Assert.Contains(DemoShowcaseCatalog.Scenario.MessageHub, DemoShowcaseCatalog.Scenarios);
        Assert.All(threads, t => Assert.Equal(DemoShowcaseCatalog.Scenario.MessageHub, t.Scenario));
        Assert.Equal(threads.Count, threads.Select(t => t.Key).Distinct(StringComparer.Ordinal).Count());

        var direct = Assert.Single(threads, t => t.Kind == DemoMessageThreadKind.Direct);
        var reservation = Assert.Single(threads, t => t.Kind == DemoMessageThreadKind.OtaReservation);
        var request = Assert.Single(threads, t => t.Kind == DemoMessageThreadKind.OtaRequest && t.Messages[^1].FromGuest);
        var answeredByTheAssistant = Assert.Single(threads, t => t.Messages[^1].Origin == MessageOrigin.Assistant);
        Assert.False(answeredByTheAssistant.Messages[^1].FromGuest);
        Assert.Null(request.BookingKey);
        Assert.NotNull(request.Channel);
        Assert.NotNull(reservation.Channel);
        Assert.Null(direct.Channel);

        foreach (var thread in threads)
        {
            var property = Assert.Single(DemoShowcaseCatalog.Properties, p => p.Key == thread.PropertyKey);
            Assert.NotEmpty(thread.Messages);
            Assert.All(thread.Messages, m => Assert.Contains("TEST", m.Text, StringComparison.Ordinal));
            if (thread.Kind != DemoMessageThreadKind.Direct)
                Assert.Contains("TEST", thread.GuestName, StringComparison.Ordinal);

            if (thread.BookingKey is null)
                continue;

            var booking = Assert.Single(property.Bookings, b => b.Key == thread.BookingKey);
            Assert.EndsWith("@example.com", booking.Email, StringComparison.Ordinal);
            if (thread.Kind == DemoMessageThreadKind.Direct)
            {
                Assert.Equal(BookingSource.Direct, booking.Source);
                Assert.Contains(booking.Status, new[] { BookingStatus.Confirmed, BookingStatus.CheckedIn, BookingStatus.CheckedOut });
                Assert.True(thread.Messages[^1].FromGuest, "the direct conversation of the demo waits for an answer");
            }
            else
            {
                Assert.True(FiscalCopy.IsOtaBookingSource(booking.Source));
            }
        }

        foreach (var thread in threads)
        {
            var minutes = thread.Messages.Select(m => m.MinutesAgo).ToList();
            Assert.Equal(minutes.OrderByDescending(m => m), minutes);
            var guestMessages = thread.Messages.Where(m => m.FromGuest).ToList();
            Assert.Equal(guestMessages.OrderByDescending(m => m.Read), guestMessages);
        }
    }

    [Fact]
    public void TouristTax_TheDemoStays_ShowEveryCase_AndTheChannelRuleTouchesNoRealComune()
    {
        var bookings = DemoShowcaseCatalog.Properties.SelectMany(p => p.Bookings.Select(b => (Property: p, Booking: b))).ToList();

        var perGuest = Assert.Single(bookings, b => b.Booking.Scenario == DemoShowcaseCatalog.Scenario.TouristTaxPerGuest);
        var guests = perGuest.Booking.Guests!;
        Assert.Contains(guests, g => g.AgeAtCheckIn < 14 && g.TaxExemptionCode is null);
        Assert.Contains(guests, g => g.AgeAtCheckIn >= 18 && g.TaxExemptionCode == TouristTaxExemptionReason.ResidentCode);
        Assert.Contains(guests, g => g.AgeAtCheckIn >= 18 && g.TaxExemptionCode is null);
        Assert.Empty(AlloggiatiRecordRules.CompositionErrors(guests.Select(g => g.Type).ToList()));

        var channelStay = Assert.Single(bookings, b => b.Booking.Scenario == DemoShowcaseCatalog.Scenario.TouristTaxChannelCollected);
        var rule = Assert.Single(DemoShowcaseCatalog.TouristTaxChannelRules);
        Assert.Equal(channelStay.Property.Key, rule.PropertyKey);
        Assert.Equal(channelStay.Booking.Source, rule.Channel);
        Assert.Equal(TouristTaxCollector.Channel, rule.Collector);
        Assert.StartsWith("https://example.com/", rule.SourceUrl, StringComparison.Ordinal);
        Assert.Contains("TEST", rule.Notes, StringComparison.Ordinal);
        Assert.StartsWith("999", channelStay.Property.Place.IstatCode, StringComparison.Ordinal);
        Assert.NotNull(channelStay.Property.DeclaredTouristTaxRate);
        Assert.Contains("TEST", channelStay.Property.DeclaredTouristTaxRate!.SourceNote, StringComparison.Ordinal);
        Assert.All(bookings.Where(b => b.Booking.Guests is not null), b =>
            Assert.EndsWith("@example.com", b.Booking.Email, StringComparison.Ordinal));
    }

    /// <summary>
    /// E03/F04/US02/T04: the demo has a stay whose identity verification passed online: the agent's Accept, the consent with a test version, the
    /// verified guest is the one who leaves the document (the head of group; the member skips the step), the lock code went to the check-in page
    /// and by e-mail. Invented guests, @example.com addresses.
    /// </summary>
    [Fact]
    public void IdentityVerification_TheDemoHasAStayWhoseVerificationPassed()
    {
        var template = Assert.Single(DemoShowcaseCatalog.CheckIns, c => c.Scenario == DemoShowcaseCatalog.Scenario.CheckInIdentityVerified);
        var property = Assert.Single(DemoShowcaseCatalog.Properties, p => p.Key == template.PropertyKey);
        var booking = Assert.Single(property.Bookings, b => b.Key == template.BookingKey);

        Assert.Equal(BiometricOutcome.Accept, template.BiometricOutcome);
        Assert.Equal(VerificationMethod.Biometric, template.Method);
        Assert.True(template.HasConsent);
        Assert.False(template.OperatorVerified);
        Assert.Contains("TEST", template.ConsentVersion, StringComparison.Ordinal);
        Assert.Equal([AccessCodeReleaseChannels.CheckInScreen, AccessCodeReleaseChannels.Email], template.LockCodeChannels);

        Assert.NotNull(booking.Guests);
        var verified = booking.Guests![template.VerifiedGuestPosition];
        Assert.True(AlloggiatiRecordRules.RequiresDocument(verified.Type));
        Assert.True(verified.AgeAtCheckIn >= 18);
        Assert.All(booking.Guests.Where((_, position) => position != template.VerifiedGuestPosition), g => Assert.False(AlloggiatiRecordRules.RequiresDocument(g.Type)));
        Assert.EndsWith("@example.com", booking.Email, StringComparison.Ordinal);
    }

    [Fact]
    public void IdentityRegister_TheDemoShowsAManualApprovalAGuestWaitingForANewPhotoAndAReopenedRejection()
    {
        var entries = DemoShowcaseCatalog.IdentityRegisterExamples;

        Assert.Contains(entries, e => e.Action == IdentityRegisterActions.Approved && IdentityVerificationMethods.Manual.Contains(e.Method));
        Assert.Contains(entries, e => e.Action == IdentityRegisterActions.NewPhotoRequested && e.Method is null);
        Assert.Contains(entries, e => e.Action == IdentityRegisterActions.Reopened && e.Method is null && e.Channels.Count == 0);
        Assert.All(entries, entry =>
        {
            var property = Assert.Single(DemoShowcaseCatalog.Properties, p => p.Key == entry.PropertyKey);
            var booking = Assert.Single(property.Bookings, b => b.Key == entry.BookingKey);
            Assert.EndsWith("@example.com", booking.Email, StringComparison.Ordinal);
            Assert.Contains(entry.Action, IdentityRegisterActions.All);
            Assert.StartsWith("TEST", entry.Note, StringComparison.Ordinal);
            if (entry.Action != IdentityRegisterActions.Reopened)
                Assert.NotEmpty(entry.Channels);
        });
    }

    [Fact]
    public void PendingVerifications_ThreeUpcomingStays_OneForEachWayToTheOperator()
    {
        var verifications = DemoShowcaseCatalog.PendingVerifications;

        Assert.Equal(3, verifications.Count);
        Assert.Equal(Enum.GetValues<DemoPendingVerificationKind>().Order(), verifications.Select(v => v.Kind).Order());
        Assert.All(verifications, verification =>
        {
            var property = Assert.Single(DemoShowcaseCatalog.Properties, p => p.Key == verification.PropertyKey);
            var booking = Assert.Single(property.Bookings, b => b.Key == verification.BookingKey);
            Assert.Equal(BookingStatus.Confirmed, booking.Status);
            Assert.True(booking.CheckInOffsetDays > 0);
            Assert.EndsWith("@example.com", booking.Email, StringComparison.Ordinal);
            Assert.Single(booking.Guests!);
            Assert.NotEqual("TIC", property.Place.RegionCode);
        });
    }

    [Fact]
    public void GuestReminderDemoHasAStayWaitingOnTheGuest()
    {
        var template = Assert.Single(DemoShowcaseCatalog.CheckIns, c => c.Scenario == DemoShowcaseCatalog.Scenario.CheckInGuestReminder);
        var property = Assert.Single(DemoShowcaseCatalog.Properties, p => p.Key == template.PropertyKey);
        var booking = Assert.Single(property.Bookings, b => b.Key == template.BookingKey);

        Assert.True(template.HasConsent);
        Assert.False(template.OperatorVerified);
        Assert.Null(template.BiometricOutcome);
        Assert.Single(booking.Guests!);
        Assert.EndsWith("@example.com", booking.Email, StringComparison.Ordinal);
    }

    [Fact]
    public void CheckInWizard_TheDemoHasStaysInTheFourStates_AndOneWithDataToComplete()
    {
        var bookings = DemoShowcaseCatalog.Properties.SelectMany(p => p.Bookings).ToList();
        DemoBookingTemplate Of(string scenario) => Assert.Single(bookings, b => b.Scenario == scenario);

        var expected = Of(DemoShowcaseCatalog.Scenario.CheckInWizardExpected);
        var arrived = Of(DemoShowcaseCatalog.Scenario.CheckInWizardArrived);
        var departed = Of(DemoShowcaseCatalog.Scenario.CheckInWizardDeparted);
        var noShow = Of(DemoShowcaseCatalog.Scenario.CheckInWizardNoShow);
        var incomplete = Of(DemoShowcaseCatalog.Scenario.CheckInWizardIncomplete);

        Assert.True(expected is { Status: BookingStatus.Confirmed, NoShow: false } && expected.CheckInOffsetDays > 0);
        Assert.True(arrived.Status == BookingStatus.CheckedIn && arrived.CheckInOffsetDays <= 0);
        Assert.Equal(BookingStatus.CheckedOut, departed.Status);
        Assert.True(noShow is { Status: BookingStatus.Confirmed, NoShow: true } && noShow.CheckInOffsetDays < 0);
        Assert.All(bookings.Where(b => b.NoShow), b => Assert.Equal(BookingStatus.Confirmed, b.Status));

        foreach (var stay in new[] { expected, arrived, departed, noShow, incomplete })
        {
            Assert.NotNull(stay.Guests);
            Assert.NotEmpty(stay.Guests!);
            Assert.Empty(AlloggiatiRecordRules.CompositionErrors(stay.Guests!.Select(g => g.Type).ToList()));
            Assert.EndsWith("@example.com", stay.Email, StringComparison.Ordinal);
        }

        Assert.Contains(incomplete.Guests!, g => g.BirthPlaceMissing);
        Assert.Contains(incomplete.Guests!, g => g.DocumentExpired && AlloggiatiRecordRules.RequiresDocument(g.Type));
        Assert.All(new[] { expected, arrived, departed, noShow }, stay =>
            Assert.DoesNotContain(stay.Guests!, g => g.BirthPlaceMissing || g.DocumentExpired));
    }

    [Fact]
    public void HostInvites_EveryTemplate_IsObviouslyTestData_WithUniqueKeys_AndEveryStateIsCovered()
    {
        var invites = DemoShowcaseCatalog.HostInvites;

        Assert.Equal(invites.Count, invites.Select(i => i.Key).Distinct(StringComparer.Ordinal).Count());
        Assert.All(invites, i => Assert.EndsWith("@example.com", i.Email, StringComparison.Ordinal));
        Assert.All(invites, i => Assert.True(i.CreatedOffsetDays < 0));
        Assert.Equal(
            Enum.GetValues<DemoHostInviteState>().Order(),
            invites.Select(i => i.State).Distinct().Order());
        Assert.Contains(DemoShowcaseCatalog.Scenario.HostInvitePending, DemoShowcaseCatalog.Scenarios);
    }

    [Fact]
    public void WelcomeLinks_TheDemoLink_IsAFixedTestTokenOfAShowcaseHouse_WithOneLinkForEachHouse()
    {
        var links = DemoShowcaseCatalog.WelcomeLinks;

        Assert.Contains(DemoShowcaseCatalog.Scenario.CrmWelcomeLink, DemoShowcaseCatalog.Scenarios);
        Assert.NotEmpty(links);
        Assert.Equal(links.Count, links.Select(link => link.Key).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(links.Count, links.Select(link => link.Token).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(links.Count, links.Select(link => link.PropertyKey).Distinct(StringComparer.Ordinal).Count());
        Assert.All(links, link =>
        {
            Assert.Contains(DemoShowcaseCatalog.Properties, property => property.Key == link.PropertyKey);
            Assert.Contains("TEST", link.Token, StringComparison.Ordinal);
            Assert.InRange(link.Token.Length, 1, PropertyWelcomeLink.TokenMaxLength);
            Assert.Matches("^[A-Za-z0-9_-]+$", link.Token);
        });
        Assert.Contains(DemoShowcaseCatalog.CrmWelcomeToken, links.Select(link => link.Token));
    }

    [Fact]
    public void ImportedContacts_TheDemoListHasAConsentAndAPastGuest_ToConfirm_AtAShowcaseHouse_AllInvented()
    {
        var imported = DemoShowcaseCatalog.ImportedContacts;

        Assert.Contains(DemoShowcaseCatalog.Scenario.CrmImportedToConfirm, DemoShowcaseCatalog.Scenarios);
        Assert.Equal(imported.Count, imported.Select(contact => contact.Key).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(imported.Count, imported.Select(contact => contact.Email).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(
            [GuestContactLegalBasis.SoftOptIn, GuestContactLegalBasis.Consent],
            imported.Select(contact => contact.Basis).Distinct().Order());
        Assert.All(imported, contact =>
        {
            Assert.Equal(DemoShowcaseCatalog.Scenario.CrmImportedToConfirm, contact.Scenario);
            Assert.Contains(DemoShowcaseCatalog.Properties, property => property.Key == contact.PropertyKey);
            Assert.EndsWith("@example.com", contact.Email, StringComparison.Ordinal);
            Assert.Contains("TEST", contact.Name, StringComparison.Ordinal);
            Assert.True(CrmNormalizer.TryNormalizeEmail(contact.Email, out _));
        });
    }

    [Fact]
    public void WelcomeLeads_TheDemoLead_LeftAnInventedAddressAtAHouseWithAWelcomePage()
    {
        var leads = DemoShowcaseCatalog.WelcomeLeads;

        Assert.Contains(DemoShowcaseCatalog.Scenario.CrmWelcomeLead, DemoShowcaseCatalog.Scenarios);
        Assert.NotEmpty(leads);
        Assert.Equal(leads.Count, leads.Select(lead => lead.Key).Distinct(StringComparer.Ordinal).Count());
        Assert.All(leads, lead =>
        {
            Assert.Equal(DemoShowcaseCatalog.Scenario.CrmWelcomeLead, lead.Scenario);
            Assert.Contains(DemoShowcaseCatalog.WelcomeLinks, link => link.PropertyKey == lead.PropertyKey);
            Assert.EndsWith("@example.com", lead.Email, StringComparison.Ordinal);
            Assert.Contains("TEST", lead.Name, StringComparison.Ordinal);
            Assert.True(CrmNormalizer.TryNormalizeEmail(lead.Email, out _));
            Assert.DoesNotContain(DemoShowcaseCatalog.ImportedContacts, imported => imported.Email == lead.Email);
        });
    }

    [Fact]
    public void WizardDrafts_TheDemoDraft_IsObviouslyTestData_InsideItsThirtyDays_AndHasPersonalDataToEncrypt()
    {
        var drafts = DemoShowcaseCatalog.WizardDrafts;

        Assert.Contains(DemoShowcaseCatalog.Scenario.WizardDrafts, DemoShowcaseCatalog.Scenarios);
        Assert.NotEmpty(drafts);
        Assert.Equal(drafts.Count, drafts.Select(d => d.Key).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(drafts.Count, drafts.Select(d => d.Type).Distinct().Count());
        Assert.All(drafts, draft =>
        {
            Assert.True(Enum.IsDefined(draft.Type));
            Assert.InRange(draft.SavedOffsetDays, 1 - WizardDraftLimits.RetentionDays, 0);

            using var data = JsonDocument.Parse(draft.DataJson);
            var split = WizardDraftPii.Split(data.RootElement);

            Assert.NotNull(split.PersonalJson);
            Assert.Contains("@example.com", split.PersonalJson, StringComparison.Ordinal);
            Assert.Contains("TEST", split.PersonalJson, StringComparison.Ordinal);
            Assert.DoesNotContain("@", split.PlainJson, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void GuestAppAccount_TheDemoGuestOfTheMobileApp_HasUpcomingPastAndCancelledStaysOfThePublicCheckout()
    {
        var stays = DemoShowcaseCatalog.Properties
            .SelectMany(p => p.Bookings.Where(b => b.Scenario == DemoShowcaseCatalog.Scenario.GuestAppAccount))
            .ToList();

        Assert.Contains(DemoShowcaseCatalog.Scenario.GuestAppAccount, DemoShowcaseCatalog.Scenarios);
        Assert.EndsWith("@example.com", DemoShowcaseCatalog.GuestAppEmail, StringComparison.Ordinal);
        Assert.All(stays, s => Assert.Equal(DemoShowcaseCatalog.GuestAppEmail, s.Email));
        // «Le mie prenotazioni» of the app lists the bookings of the public checkout only, and the demo must not reach Stripe: paid at the property.
        Assert.All(stays, s => Assert.Equal(BookingSource.Direct, s.Source));
        Assert.All(stays, s => Assert.Equal(PaymentOption.OnSite, s.PaymentOption));
        Assert.Equal(stays.Count, stays.Select(s => s.Key).Distinct(StringComparer.Ordinal).Count());
        Assert.Contains(stays, s => s.CheckInOffsetDays > 0 && s.Status == BookingStatus.Confirmed);
        Assert.Contains(stays, s => s.CheckInOffsetDays < 0 && s.Status == BookingStatus.CheckedOut);
        Assert.Contains(stays, s => s.Status == BookingStatus.Cancelled && s.CancellationReason == BookingCancellationReason.GuestRequested);
    }

    [Fact]
    public void ReportYearOverYear_TheDemoHasFinishedStaysAboutOneYearAgo_OnSeveralChannels()
    {
        var stays = DemoShowcaseCatalog.Properties
            .SelectMany(p => p.Bookings.Where(b => b.Scenario == DemoShowcaseCatalog.Scenario.ReportYearOverYear))
            .ToList();

        Assert.Contains(DemoShowcaseCatalog.Scenario.ReportYearOverYear, DemoShowcaseCatalog.Scenarios);
        Assert.NotEmpty(stays);
        Assert.All(stays, s => Assert.EndsWith("@example.com", s.Email, StringComparison.Ordinal));
        Assert.All(stays, s => Assert.Equal(BookingStatus.CheckedOut, s.Status));
        Assert.All(stays, s => Assert.InRange(s.CheckInOffsetDays, -400, -300));
        Assert.Equal(stays.Count, stays.Select(s => s.Key).Distinct(StringComparer.Ordinal).Count());
        Assert.True(stays.Select(s => s.Source).Distinct().Count() >= 3, "A comparison by channel needs several channels.");
        Assert.True(
            DemoShowcaseCatalog.Properties.Count(p => p.Bookings.Any(b => b.Scenario == DemoShowcaseCatalog.Scenario.ReportYearOverYear)) >= 2,
            "A comparison by property needs more than one property.");
    }

    [Fact]
    public void Catalog_NoDemoProperty_HasTwoStaysOnTheSameNight()
    {
        foreach (var property in DemoShowcaseCatalog.Properties)
        {
            var taken = property.Bookings
                .Where(b => b.Status != BookingStatus.Cancelled)
                .OrderBy(b => b.CheckInOffsetDays)
                .ToList();
            for (var index = 1; index < taken.Count; index++)
            {
                var before = taken[index - 1];
                Assert.True(
                    before.CheckInOffsetDays + before.Nights <= taken[index].CheckInOffsetDays,
                    $"{property.Key}: the stays {before.Key} and {taken[index].Key} take the same night.");
            }
        }
    }

    [Fact]
    public void PropertyOwnerships_TheSharesOfEachDemoProperty_AddUpToOneHundred_AndOneHouseIsCoOwned()
    {
        var ownerships = DemoShowcaseCatalog.PropertyOwnerships;
        var owners = DemoShowcaseCatalog.PropertyOwners.Select(o => o.Key).ToHashSet(StringComparer.Ordinal);
        var properties = DemoShowcaseCatalog.Properties.Select(p => p.Key).ToHashSet(StringComparer.Ordinal);

        Assert.All(ownerships, o =>
        {
            Assert.Contains(o.OwnerKey, owners);
            Assert.Contains(o.PropertyKey, properties);
            Assert.Contains(o.Scenario, DemoShowcaseCatalog.Scenarios);
            Assert.Equal(DemoShowcaseCatalog.PropertyOwners.Single(x => x.Key == o.OwnerKey).OwnershipSharePercent, o.SharePercent);
        });
        Assert.All(ownerships.GroupBy(o => o.PropertyKey), house => Assert.Equal(100m, house.Sum(o => o.SharePercent)));

        var agencyOwner = Assert.Single(ownerships, o => o.Scenario == DemoShowcaseCatalog.Scenario.PropertyOwnerAgency);
        Assert.Contains(
            DemoShowcaseCatalog.Properties.Single(p => p.Key == agencyOwner.PropertyKey).Bookings,
            b => b.Status == BookingStatus.CheckedOut);
        var shared = ownerships.Where(o => o.Scenario == DemoShowcaseCatalog.Scenario.OwnerShares).ToList();
        Assert.Equal(2, shared.Count);
        Assert.All(shared, o => Assert.Equal(50m, o.SharePercent));
        Assert.Single(shared.Select(o => o.PropertyKey).Distinct(StringComparer.Ordinal));
    }

    [Fact]
    public void PropertySiteProfile_TheDemoHouseHasItsHeadlineAndDescriptionInEnglish_SoItCanBePublished()
    {
        var house = Assert.Single(
            DemoShowcaseCatalog.Properties,
            p => p.Scenarios.Contains(DemoShowcaseCatalog.Scenario.PropertySiteProfile));
        var english = house.SiteProfile?.Translations?["en"];

        Assert.False(string.IsNullOrWhiteSpace(english?.Title));
        Assert.False(string.IsNullOrWhiteSpace(english?.Description));
        Assert.True(english!.Title!.Length <= SitePropertyProfileRules.ListingTextMaxLength(ListingTextField.Title));
    }

    [Fact]
    public void AskGuideDraft_TheDemoHouseIsAShortRentWithTheTimesAndRulesTheDraftsAreBuiltOn()
    {
        var house = Assert.Single(
            DemoShowcaseCatalog.Properties,
            p => p.Scenarios.Contains(DemoShowcaseCatalog.Scenario.AskGuideDraft));

        Assert.Contains(DemoShowcaseCatalog.Scenario.AskGuideDraft, DemoShowcaseCatalog.Scenarios);
        Assert.Equal(RentalMode.Short, house.Mode);
        Assert.NotNull(house.Profile?.CheckInFrom);
        Assert.NotNull(house.Profile?.CheckOutBy);
        Assert.NotNull(house.Profile?.Smoking);
        Assert.NotNull(house.Profile?.Pets);
        Assert.NotNull(house.Profile?.QuietHoursFrom);
    }

    [Fact]
    public void PublicExactPosition_TheDemoHouseIsPublishedWithAPositionOfItsHost_InsideItsComune()
    {
        var house = Assert.Single(
            DemoShowcaseCatalog.Properties,
            p => p.Scenarios.Contains(DemoShowcaseCatalog.Scenario.PublicExactPosition));

        Assert.Contains(DemoShowcaseCatalog.Scenario.PublicExactPosition, DemoShowcaseCatalog.Scenarios);
        Assert.True(house.Publish);
        var position = Assert.IsType<DemoPosition>(house.Position);
        Assert.NotNull(PublicPropertyPosition.Exact(position.Latitude, position.Longitude));
        Assert.True(ComuneCentroids.TryGet(house.Place.IstatCode, out var centre));
        Assert.InRange(position.Latitude - centre.Latitude, -0.05m, 0.05m);
        Assert.InRange(position.Longitude - centre.Longitude, -0.05m, 0.05m);
    }

    [Fact]
    public void PropertyRoomsAndDiscounts_TheDemoHouseHasValidRoomsMatchingItsCounters_AndAWeekAndAMonthDiscount()
    {
        var house = Assert.Single(
            DemoShowcaseCatalog.Properties,
            p => p.Scenarios.Contains(DemoShowcaseCatalog.Scenario.PropertyRoomsAndDiscounts));

        var rooms = PropertyRoomRules.Normalize([.. (house.Rooms ?? []).Select(room => new RoomInput(null, room.Type, room.Beds))]);
        var tiers = StayDiscountRules.Normalize([.. (house.StayDiscounts ?? []).Select(tier => new StayDiscountTier(tier.MinNights, tier.PercentOff))]);

        Assert.Contains(DemoShowcaseCatalog.Scenario.PropertyRoomsAndDiscounts, DemoShowcaseCatalog.Scenarios);
        Assert.Equal(house.Bedrooms, rooms.Bedrooms);
        Assert.Equal(house.Profile!.Beds, rooms.Beds);
        Assert.Equal([7, 28], tiers.Select(tier => tier.MinNights));
        Assert.Equal(ChildrenPolicy.Yes, house.Profile.Children);
    }

    [Fact]
    public void StaySupplements_TheDemoHouseChargesChildrenByAgeAndPetsPerStay_WithValidBands()
    {
        var house = Assert.Single(
            DemoShowcaseCatalog.Properties,
            p => p.Scenarios.Contains(DemoShowcaseCatalog.Scenario.StaySupplements));

        var bands = ChildRateBands.Normalize(house.Profile?.ChildRateBands);

        Assert.Contains(DemoShowcaseCatalog.Scenario.StaySupplements, DemoShowcaseCatalog.Scenarios);
        Assert.True(ChildRateBands.AgeMatters(bands));
        Assert.Equal(0m, ChildRateBands.AmountFor(bands, 1));
        Assert.Equal(15m, ChildRateBands.AmountFor(bands, 8));
        Assert.Equal(25m, ChildRateBands.AmountFor(bands, 17));
        Assert.Equal(30m, house.Profile!.PetFee);
        Assert.Equal(PetFeeUnit.PerStay, house.Profile.PetFeeUnit);
        Assert.NotEqual(PetsPolicy.No, house.Profile.Pets);
    }

    [Fact]
    public void PopupAlerts_TheDemoHostHasOneOpenAndOneSnoozedAlert_AboutStaysAndHousesOfTheShowcase()
    {
        var alerts = DemoShowcaseCatalog.PopupAlerts;
        var houses = DemoShowcaseCatalog.Properties.ToDictionary(p => p.Key, StringComparer.Ordinal);

        Assert.Contains(DemoShowcaseCatalog.Scenario.PopupAlerts, DemoShowcaseCatalog.Scenarios);
        Assert.Equal(alerts.Count, alerts.Select(a => a.Key).Distinct(StringComparer.Ordinal).Count());
        Assert.Single(alerts, a => a.SnoozedForHours is null);
        Assert.Single(alerts, a => a.SnoozedForHours > 0);
        Assert.All(alerts, a => Assert.Equal(DemoShowcaseCatalog.Scenario.PopupAlerts, a.Scenario));
        Assert.All(alerts, a => Assert.True(Enum.IsDefined(a.Type) && Enum.IsDefined(a.Urgency)));

        Assert.All(alerts, a =>
        {
            Assert.True(houses.TryGetValue(a.PropertyKey, out var house), $"{a.Key}: no demo property {a.PropertyKey}.");
            if (a.BookingKey is not null)
                Assert.Contains(house!.Bookings, b => b.Key == a.BookingKey);
        });
    }

    [Fact]
    public void TouristTaxPaid_TheDemoHasStaysThatCarryTaxAndAPaymentOfPartOfIt_ValidForTheRulesOfARealPayment()
    {
        var payment = Assert.Single(DemoShowcaseCatalog.TouristTaxRemittances);
        var house = Assert.Single(DemoShowcaseCatalog.Properties, p => p.Key == payment.PropertyKey);
        var stays = house.Bookings.Where(b => b.Scenario == DemoShowcaseCatalog.Scenario.TouristTaxPaid).ToList();
        var taxed = stays.Where(s => (s.TouristTax ?? 0m) > 0m).ToList();

        Assert.Contains(DemoShowcaseCatalog.Scenario.TouristTaxPaid, DemoShowcaseCatalog.Scenarios);
        Assert.Equal(DemoShowcaseCatalog.Scenario.TouristTaxPaid, payment.Scenario);
        Assert.Equal(stays.Count, stays.Select(s => s.Key).Distinct(StringComparer.Ordinal).Count());
        Assert.All(stays, s => Assert.EndsWith("@example.com", s.Email, StringComparison.Ordinal));
        Assert.All(stays, s => Assert.Equal(BookingStatus.CheckedOut, s.Status));
        Assert.All(stays, s => Assert.True(s.CheckInOffsetDays + s.Nights <= 0, $"{s.Key} is not over."));
        Assert.True(taxed.Count >= 2, "The comune needs two stays that carry tax: one paid and one still to pay.");
        Assert.Contains(stays, s => (s.TouristTax ?? 0m) == 0m);

        var anchor = new DateOnly(2026, 11, 6);
        Assert.True(TouristTaxSummaryRules.IsValidAmount(payment.PaidAmount));
        Assert.True(TouristTaxSummaryRules.IsValidRemittancePeriod(
            anchor.AddDays(payment.PeriodFromOffsetDays), anchor.AddDays(payment.PeriodToOffsetDays)));
        Assert.True(payment.PaidOnOffsetDays <= 0);
        Assert.Contains("TEST", payment.Reference, StringComparison.Ordinal);

        var inside = taxed
            .Where(s => s.CheckInOffsetDays >= payment.PeriodFromOffsetDays && s.CheckInOffsetDays <= payment.PeriodToOffsetDays)
            .ToList();
        Assert.NotEmpty(inside);
        Assert.Equal(payment.PaidAmount, inside.Sum(s => s.TouristTax ?? 0m));
        Assert.True(taxed.Count > inside.Count);
    }

    [Fact]
    public void DocumentArchive_TheDemoHouseHasTheCertificatesOfItsRegion_AndAnInventedReceiptOfItsTouristTaxPayment()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.DocumentArchive, DemoShowcaseCatalog.Scenarios);
        var house = Assert.Single(DemoShowcaseCatalog.Properties, p => p.Scenarios.Contains(DemoShowcaseCatalog.Scenario.DocumentArchive));

        Assert.True(house.Publish);
        Assert.NotEmpty(DemoRequiredDocuments.ForRegion(new ComplianceOptions().RequiredDocuments, house.Place.RegionCode));

        var payment = Assert.Single(DemoShowcaseCatalog.TouristTaxRemittances, t => t.PropertyKey == house.Key);
        Assert.Equal(DemoShowcaseCatalog.Scenario.TouristTaxPaid, payment.Scenario);
        Assert.Contains(DemoShowcaseCatalog.Scenario.TouristTaxPaid, house.Scenarios);
        Assert.Contains("TEST", payment.Reference, StringComparison.Ordinal);
    }

    [Fact]
    public void MarketplacePartners_TheDemoPartner_IsObviouslyTestData_InBothLanguages_AndTheHostDeclaredItActivatedInThePast()
    {
        var partners = DemoShowcaseCatalog.MarketplacePartners;
        var activations = DemoShowcaseCatalog.MarketplaceActivations;

        Assert.Contains(DemoShowcaseCatalog.Scenario.MarketplacePartnersVisible, DemoShowcaseCatalog.Scenarios);
        Assert.Contains(DemoShowcaseCatalog.Scenario.MarketplaceActivationDeclared, DemoShowcaseCatalog.Scenarios);
        Assert.NotEmpty(partners);
        Assert.NotEmpty(activations);
        Assert.Equal(partners.Count, partners.Select(p => p.Key).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(partners.Count, partners.Select(p => p.Code).Distinct(StringComparer.Ordinal).Count());
        Assert.All(partners, partner =>
        {
            Assert.Contains("TEST", partner.Name, StringComparison.Ordinal);
            Assert.Equal("https://example.com/", partner.WebsiteUrl);
            Assert.Matches("^[a-z0-9]+(-[a-z0-9]+)*$", partner.Code);
            Assert.True(partner.Code.Length <= MarketplacePartner.CodeMaxLength && partner.Name.Length <= MarketplacePartner.NameMaxLength);
            Assert.True(Enum.IsDefined(partner.Job) && Enum.IsDefined(partner.InvoicedBy));
            Assert.Equal(DemoShowcaseCatalog.Scenario.MarketplacePartnersVisible, partner.Scenario);
            foreach (var text in new[] { partner.Italian, partner.English })
            {
                Assert.InRange(text.Benefit.Length, 1, MarketplacePartnerText.BenefitMaxLength);
                Assert.Contains("TEST", text.Benefit, StringComparison.Ordinal);
                Assert.NotEmpty(text.Faq);
            }

            Assert.NotEqual(partner.Italian.Benefit, partner.English.Benefit);
        });

        Assert.All(activations, activation =>
        {
            Assert.Contains(partners, partner => partner.Key == activation.PartnerKey);
            Assert.True(activation.DeclaredOffsetDays < 0, $"{activation.Key} is not declared in the past.");
            Assert.Equal(DemoShowcaseCatalog.Scenario.MarketplaceActivationDeclared, activation.Scenario);
        });
    }

    [Fact]
    public void ListingChannelStates_TheDemoHouseShowsPublishedToFixAndManagedOnChannel_WithAnErrorOnlyWhereThereIsOneToFix()
    {
        var house = Assert.Single(
            DemoShowcaseCatalog.Properties,
            p => p.Scenarios.Contains(DemoShowcaseCatalog.Scenario.ListingChannelStates));
        var states = house.ChannelStates ?? [];

        Assert.Contains(DemoShowcaseCatalog.Scenario.ListingChannelStates, DemoShowcaseCatalog.Scenarios);
        Assert.Equal(states.Count, states.Select(s => s.ChannelCode).Distinct(StringComparer.Ordinal).Count());
        Assert.Contains(states, s => s.Status == ChannelPublishStatus.Published);
        Assert.Contains(states, s => s.Status == ChannelPublishStatus.ToFix && s.ErrorCode is not null && s.ErrorMessage is not null);
        Assert.Contains(states, s => s.Status == ChannelPublishStatus.ManagedOnChannel);
        Assert.All(states.Where(s => s.Status != ChannelPublishStatus.ToFix), s => Assert.Null(s.ErrorCode));
    }

    /// <summary>
    /// NF-74, NF-77 (E08/F03/US03/T02): the booking page of the demo shows a booking of a channel with all its amounts and flags, one with only what
    /// Octorate gives today, a booking of the booking site whose mirror is synced and a booking the host entered whose change Octorate refused. The
    /// reservations, the amounts and the mirrors are invented (TEST) and come only with the bookings that can have them.
    /// </summary>
    [Fact]
    public void BookingOtaAmounts_TheDemoHasTwoBookingsOfAChannelASyncedMirrorAndAConflict_AllInvented()
    {
        var stays = DemoShowcaseCatalog.Properties
            .SelectMany(p => p.Bookings.Where(b => b.Scenario == DemoShowcaseCatalog.Scenario.BookingOtaAmounts))
            .ToList();

        Assert.Contains(DemoShowcaseCatalog.Scenario.BookingOtaAmounts, DemoShowcaseCatalog.Scenarios);
        Assert.NotEmpty(stays);
        Assert.Equal(stays.Count, stays.Select(s => s.Key).Distinct(StringComparer.Ordinal).Count());
        Assert.All(stays, s => Assert.EndsWith("@example.com", s.Email, StringComparison.Ordinal));
        Assert.All(stays, s => Assert.NotNull(s.Ota));
        Assert.All(stays, s => Assert.Equal(BookingStatus.Confirmed, s.Status));

        var reservationIds = stays.Select(s => s.Ota!.ReservationId).ToList();
        Assert.Equal(reservationIds.Count, reservationIds.Distinct(StringComparer.Ordinal).Count());
        Assert.All(reservationIds, id =>
        {
            Assert.Contains("TEST", id, StringComparison.Ordinal);
            Assert.InRange(id.Length, 1, Booking.OctorateReservationIdMaxLength);
        });

        var channel = stays.Where(s => OtaChannelActionPolicy.IsChannelBooking(s.Source, s.Ota!.ReservationId)).ToList();
        Assert.Equal(2, channel.Count);
        var full = Assert.Single(channel, s => s.Ota!.Commission is not null).Ota!;
        Assert.NotNull(full.Net);
        Assert.NotNull(full.Paid);
        Assert.NotNull(full.Balance);
        Assert.NotNull(full.CompanyCollect);
        Assert.NotNull(full.CommissionIncludedInPayments);
        Assert.Equal(full.Paid - full.Commission, full.Net);
        Assert.Equal(0m, full.Balance);
        var sparse = Assert.Single(channel, s => s.Ota!.Commission is null).Ota!;
        Assert.NotNull(sparse.Paid);
        Assert.Null(sparse.Net);
        Assert.Null(sparse.Balance);
        Assert.Null(sparse.CompanyCollect);

        foreach (var figure in stays.SelectMany(s => new[] { s.Ota!.Commission, s.Ota.Net, s.Ota.Paid, s.Ota.Balance }).OfType<decimal>())
            Assert.Equal(figure, decimal.Round(figure, 2));

        Assert.All(stays.Except(channel), s =>
        {
            Assert.Null(s.Ota!.Commission);
            Assert.Null(s.Ota.Net);
            Assert.Null(s.Ota.Paid);
            Assert.Null(s.Ota.Balance);
            Assert.Null(s.Ota.CompanyCollect);
            Assert.Null(s.Ota.CommissionIncludedInPayments);
        });

        var synced = Assert.Single(stays, s => s.Ota!.Sync?.State == OctorateSyncState.Synced);
        Assert.Equal(BookingSource.Direct, synced.Source);
        Assert.False(OtaChannelActionPolicy.IsChannelBooking(synced.Source, synced.Ota!.ReservationId));
        Assert.Null(synced.Ota.Sync!.ErrorCode);

        var conflict = Assert.Single(stays, s => s.Ota!.Sync?.State == OctorateSyncState.Conflict);
        var mirror = conflict.Ota!.Sync!;
        Assert.Equal(BookingSource.Manual, conflict.Source);
        Assert.Contains(mirror.ErrorCode!, OctorateSyncErrorCodes.MessageKeys.Keys);
        Assert.NotEqual(0, mirror.VersionCheckInShiftDays);
        Assert.NotNull(mirror.VersionGuests);
        Assert.True(OctorateBookingSync.IsRetryable(mirror.State));

        Assert.All(channel, s => Assert.Null(s.Ota!.Sync));
    }

    [Fact]
    public void ComplianceTrafficLight_TheDemoHasAnEntrustedStayInYellowAndOneWithAnArchivedReceiptInGreen_AllInvented()
    {
        var stays = DemoShowcaseCatalog.Properties
            .SelectMany(p => p.Bookings.Where(b => b.Compliance is not null).Select(b => (Property: p, Booking: b)))
            .ToList();

        Assert.Contains(DemoShowcaseCatalog.Scenario.ComplianceTrafficLight, DemoShowcaseCatalog.Scenarios);
        Assert.Equal(2, stays.Count);
        Assert.All(stays, s => Assert.Equal(DemoShowcaseCatalog.Scenario.ComplianceTrafficLight, s.Booking.Scenario));
        Assert.All(stays, s => Assert.EndsWith("@example.com", s.Booking.Email, StringComparison.Ordinal));
        Assert.All(stays, s =>
        {
            Assert.NotEmpty(s.Booking.Guests!);
            Assert.Empty(AlloggiatiRecordRules.CompositionErrors(s.Booking.Guests!.Select(g => g.Type).ToList()));
        });

        var entrusted = Assert.Single(stays, s => s.Booking.Compliance!.GuestsEntrusted);
        var sender = Assert.Single(DemoShowcaseCatalog.Properties, p => p.ComplianceSender is not null);
        Assert.Equal(entrusted.Property.Key, sender.Key);
        Assert.Equal(ComplianceSenderType.ChannelManager, sender.ComplianceSender!.Sender);
        Assert.True(sender.ComplianceSender.ActivationDeclared);
        Assert.NotEqual("TIC", sender.Place.RegionCode);
        Assert.DoesNotMatch("^999", sender.Place.IstatCode);
        Assert.Equal(BookingStatus.CheckedIn, entrusted.Booking.Status);
        Assert.Equal(0, entrusted.Booking.CheckInOffsetDays);
        Assert.True(entrusted.Booking.Nights > 1);
        Assert.False(entrusted.Booking.Compliance!.ReceiptArchived);

        var archived = Assert.Single(stays, s => s.Booking.Compliance!.ReceiptArchived);
        Assert.False(archived.Booking.Compliance!.GuestsEntrusted);
        Assert.Equal(BookingStatus.CheckedOut, archived.Booking.Status);
        Assert.InRange(archived.Booking.CheckInOffsetDays, 1 - new ComplianceOptions().StatusLookbackDays, -1);
        Assert.Null(archived.Property.ComplianceSender);

        var key = StorageKeys.ManualComplianceProof(Guid.NewGuid(), Guid.NewGuid(), "ricevuta-di-test.pdf");
        Assert.True(StorageKeys.IsValid(key), key);
        Assert.StartsWith("compliance-proofs/", key, StringComparison.Ordinal);
        Assert.InRange(key.Length, 1, ManualComplianceProof.FileKeyMaxLength);
    }

    [Fact]
    public void CrmCheckInSoftOptIn_TheDemoHasAGuestOnSoftOptInAndOneWhoObjectedAtTheCheckIn_BothPurchasesWithTheirOwnInventedAddress()
    {
        var stays = DemoShowcaseCatalog.Properties
            .SelectMany(p => p.Bookings.Where(b => b.Scenario == DemoShowcaseCatalog.Scenario.CrmCheckInSoftOptIn))
            .ToList();

        Assert.Contains(DemoShowcaseCatalog.Scenario.CrmCheckInSoftOptIn, DemoShowcaseCatalog.Scenarios);
        Assert.Equal(2, stays.Count);
        Assert.All(stays, b => Assert.True(b.CheckInSoftOptIn && CrmContactRules.IsPurchase(b.Status) && !OtaForwardAddress.IsOtaSource(b.Source)));
        Assert.All(stays, b => Assert.EndsWith("@example.com", b.Email, StringComparison.Ordinal));
        Assert.Single(stays, b => b.CheckInObjection);
        Assert.DoesNotContain(
            DemoShowcaseCatalog.Properties.SelectMany(p => p.Bookings),
            b => (b.CheckInSoftOptIn || b.CheckInObjection) && b.Scenario != DemoShowcaseCatalog.Scenario.CrmCheckInSoftOptIn);
        Assert.Equal(stays.Count, stays.Select(b => b.Email).Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void CrmProfiles_TheDemoHasAReturningGuestAnOtaGuestADirectCustomerACheckInConsentAnUndeliverableAddressAndTwoGuestsSharingAPhone_AllInvented()
    {
        var stays = DemoShowcaseCatalog.Properties
            .SelectMany(p => p.Bookings.Where(b => b.Scenario == DemoShowcaseCatalog.Scenario.CrmProfiles).Select(b => (House: p.Key, Booking: b)))
            .ToList();

        Assert.Contains(DemoShowcaseCatalog.Scenario.CrmProfiles, DemoShowcaseCatalog.Scenarios);
        Assert.NotEmpty(stays);
        Assert.Equal(stays.Count, stays.Select(s => s.Booking.Key).Distinct(StringComparer.Ordinal).Count());
        Assert.All(stays, s => Assert.EndsWith("@example.com", s.Booking.Email, StringComparison.Ordinal));
        Assert.All(stays, s => Assert.NotEqual(BookingStatus.Cancelled, s.Booking.Status));
        Assert.Contains("TEST", DemoShowcaseCatalog.CrmTextVersion, StringComparison.Ordinal);

        var returning = Assert.Single(
            stays.GroupBy(s => s.Booking.Email, StringComparer.Ordinal),
            group => group.Count() == 2 && group.Select(s => s.House).Distinct(StringComparer.Ordinal).Count() == 2);
        Assert.Contains(returning, s => s.Booking.Status == BookingStatus.CheckedOut && s.Booking.CheckInOffsetDays + s.Booking.Nights <= 0);
        Assert.Contains(returning, s => s.Booking.Status == BookingStatus.Confirmed && s.Booking.CheckInOffsetDays > 0);

        Assert.Contains(stays, s => OtaForwardAddress.IsOtaSource(s.Booking.Source));
        Assert.Contains(
            stays,
            s => s.Booking.Source == BookingSource.Direct && s.Booking.SoftOptInNotice && CrmContactRules.IsPurchase(s.Booking.Status));
        Assert.Contains(stays, s => s.Booking.CheckInMarketingConsent);

        var bounced = Assert.Single(stays, s => s.Booking.UndeliverableEmail);
        Assert.True(bounced.Booking.SoftOptInNotice && CrmContactRules.IsPurchase(bounced.Booking.Status),
            "The undeliverable address must be one the guest could otherwise be written to, so the card shows the bounce and not a missing basis.");
        Assert.Single(stays, s => s.Booking.Email == bounced.Booking.Email);
        Assert.DoesNotContain(
            DemoShowcaseCatalog.Properties.SelectMany(p => p.Bookings),
            b => b.UndeliverableEmail && b.Scenario != DemoShowcaseCatalog.Scenario.CrmProfiles);

        var sharing = stays.Where(s => s.Booking.Phone == DemoShowcaseCatalog.CrmSharedPhone).ToList();
        Assert.Equal(2, sharing.Count);
        Assert.Equal(2, sharing.Select(s => s.Booking.Email).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(2, sharing.Select(s => CrmNormalizer.NormalizeName(s.Booking.FirstName, s.Booking.LastName)).Distinct(StringComparer.Ordinal).Count());
        Assert.NotNull(CrmNormalizer.NormalizePhone(DemoShowcaseCatalog.CrmSharedPhone));
        Assert.Null(CrmNormalizer.NormalizePhone("+390000000000"));
    }

    [Fact]
    public void InvoiceData_TheDemoHasAFinishedDirectStayWithAnInvoiceRecipientThatPassesTheRulesOfARealOne_AllInvented()
    {
        var stays = DemoShowcaseCatalog.Properties
            .SelectMany(p => p.Bookings.Where(b => b.Scenario == DemoShowcaseCatalog.Scenario.InvoiceData))
            .ToList();

        Assert.Contains(DemoShowcaseCatalog.Scenario.InvoiceData, DemoShowcaseCatalog.Scenarios);
        var stay = Assert.Single(stays);
        var data = stay.InvoiceData;
        Assert.NotNull(data);
        Assert.Equal(BookingSource.Direct, stay.Source);
        Assert.Equal(BookingStatus.CheckedOut, stay.Status);
        Assert.EndsWith("@example.com", stay.Email, StringComparison.Ordinal);

        Assert.Contains("TEST", data.Name, StringComparison.Ordinal);
        Assert.EndsWith(".example.com", data.Pec!, StringComparison.Ordinal);
        Assert.Equal(InvoiceDataSource.Host, data.Source);

        var state = new SaveInvoiceDataCommand
        {
            RecipientKind = data.Kind,
            Name = data.Name,
            FiscalCode = data.FiscalCode,
            VatNumber = data.VatNumber,
            AddressStreet = data.AddressStreet,
            AddressCivic = data.AddressCivic,
            PostalCode = data.PostalCode,
            City = data.City,
            Province = data.Province,
            CountryCode = BookingInvoiceData.DefaultCountryCode,
            SdiRecipientCode = data.SdiRecipientCode,
            Pec = data.Pec,
        };
        Assert.Empty(InvoiceDataFormats.Validate(state, requireIdentification: true));
    }

    /// <summary>
    /// E10/F01/US01/T04 (NF-104, NF-106): the activation with Octorate has template data (a scenario without it fails here and in the coverage test
    /// above): a test connection whose account says TEST, three short-rent houses of the template whose bookings flow is, by the real rules of the
    /// flow status, in three different states (active; every prerequisite met and not activated; listing not confirmed), invented listing ids that
    /// say TEST, and one deferred part that the plan lets the host defer.
    /// </summary>
    [Fact]
    public void OnboardingActivation_TheDemoOrgHasATestConnection_ThreeHousesInDifferentFlowStates_AndADeferredPart()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.OnboardingActivation, DemoShowcaseCatalog.Scenarios);
        var activation = Assert.Single(DemoShowcaseCatalog.OnboardingActivations);
        Assert.Equal(DemoShowcaseCatalog.Scenario.OnboardingActivation, activation.Scenario);
        Assert.Contains("TEST", activation.AccountId, StringComparison.Ordinal);
        Assert.True(activation.AccountId.Length <= OctorateConnection.AccountIdMaxLength);
        Assert.Equal(3, activation.Properties.Select(p => p.PropertyKey).Distinct(StringComparer.Ordinal).Count());

        var connected = FlowPrerequisite.Holds(OnboardingPrerequisiteKeys.Connection);
        var states = new List<(string State, string? Reason)>();
        foreach (var house in activation.Properties)
        {
            var template = Assert.Single(DemoShowcaseCatalog.Properties, p => p.Key == house.PropertyKey);
            Assert.Equal(RentalMode.Short, template.Mode);
            Assert.Contains(DemoShowcaseCatalog.Scenario.OnboardingActivation, template.Scenarios);
            if (house.AccommodationId is { } accommodation)
            {
                Assert.Contains("TEST", accommodation, StringComparison.Ordinal);
                Assert.True(accommodation.Length <= OctorateListingMapping.AccommodationIdMaxLength);
            }

            var mapping = house.AccommodationId is null
                ? FlowPrerequisite.Lacks(OnboardingPrerequisiteKeys.Mapping, OnboardingFlowReasons.MappingUnconfirmed)
                : FlowPrerequisite.Holds(OnboardingPrerequisiteKeys.Mapping);
            var row = house.ActivatedFlows.Contains(OnboardingFlow.Bookings)
                ? new PropertyFlowActivation { PropertyId = Guid.NewGuid(), Flow = OnboardingFlow.Bookings, ActivatedByUserId = "auth0|demo" }
                : null;
            var status = OnboardingFlowStatusRules.Evaluate(
                new FlowPropertyFacts(Guid.NewGuid(), template.Name, template.Place.City, template.Mode, true),
                OnboardingFlow.Bookings,
                row,
                FlowReadiness.Needing(connected, mapping));
            states.Add((status.State, status.Reason));
        }

        Assert.Equal(3, states.Distinct().Count());
        Assert.Contains((OnboardingFlowStates.Active, (string?)null), states);
        Assert.Contains((OnboardingFlowStates.ToComplete, (string?)OnboardingFlowReasons.FlowNotActivated), states);
        Assert.Contains((OnboardingFlowStates.ToComplete, (string?)OnboardingFlowReasons.MappingUnconfirmed), states);

        Assert.True(OnboardingPartCatalog.IsDeferrable(activation.DeferredPart));
        Assert.InRange(activation.RemindInDays, 1, OnboardingPlanLimits.MaxRemindDays);
    }

    [Fact]
    public void CalendarDayRules_TheDemoHouseHasRulesTheServiceWouldStore_OnNightsWithoutAStay()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.CalendarDayRules, DemoShowcaseCatalog.Scenarios);
        var house = Assert.Single(
            DemoShowcaseCatalog.Properties,
            p => p.Scenarios.Contains(DemoShowcaseCatalog.Scenario.CalendarDayRules));
        var rules = house.DayRules ?? [];

        Assert.True(house.Publish);
        Assert.NotEmpty(rules);
        Assert.Equal(rules.Count, rules.Select(rule => rule.OffsetDays).Distinct().Count());
        foreach (var rule in rules)
        {
            var values = new DayRuleValues(
                rule.Price, rule.MinNights, rule.MaxNights, rule.ClosedToArrival, rule.ClosedToDeparture, rule.MinAdvanceDays, rule.MaxAdvanceDays, rule.ClosedToSale);
            Assert.True(values.HasAny, $"The rule of night +{rule.OffsetDays} has no value: a row exists only while a value is set.");
            Assert.Null(DayRuleRules.Validate(values));
            Assert.True(rule.Price is not { } price || price == DayRuleRules.RoundPrice(price));
            Assert.True(rule.OffsetDays > 0, "A rule of the demo is for a night ahead of the reset.");
        }

        var stayNights = house.Bookings
            .SelectMany(booking => Enumerable.Range(booking.CheckInOffsetDays, booking.Nights))
            .ToHashSet();
        Assert.DoesNotContain(rules, rule => stayNights.Contains(rule.OffsetDays));

        Assert.Contains(rules, rule => rule.Price is not null);
        Assert.Contains(rules, rule => rule.MinNights is > 1);
        Assert.Contains(rules, rule => rule.ClosedToArrival);
        Assert.Contains(rules, rule => rule.ClosedToDeparture);
        Assert.Contains(DemoShowcaseCatalog.Scenario.CalendarClosedToSale, house.Scenarios);
        Assert.Contains(rules, rule => rule.ClosedToSale);
        Assert.Contains(rules, rule => rule.MaxNights is not null);
        Assert.Contains(rules, rule => rule.MinAdvanceDays is not null || rule.MaxAdvanceDays is not null);
    }

    [Fact]
    public void FiscalIssuerProfile_TheDemoOrgHasACompleteProfileOfItsIssuer_InventedAndIssuedByCasazen()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.FiscalIssuerProfile, DemoShowcaseCatalog.Scenarios);
        var profile = Assert.Single(DemoShowcaseCatalog.FiscalIssuerProfiles);
        Assert.Equal(DemoShowcaseCatalog.Scenario.FiscalIssuerProfile, profile.Scenario);
        Assert.Contains("TEST", profile.LegalName, StringComparison.Ordinal);
        Assert.True(profile.ConfirmedOffsetDays <= 0);

        // CasaZen is the only issuer since 2026-11-14 (E11/F01/US01/T01): the demo profile says so, never a retired mode, with an Italian regime.
        Assert.Equal(DocumentIssuerMode.CasaZen, profile.Mode);
        Assert.False(FiscalDocumentRules.IsRetiredMode(profile.Mode));
        Assert.True(Enum.IsDefined(profile.Regime));
        Assert.True(FiscalDocumentRules.IsRegimeOfCountry(profile.Regime, "IT"));
        var issuer = new IssuerData(
            profile.LegalName, profile.AddressStreet, profile.AddressCivic, profile.PostalCode, profile.City, profile.Province, "IT",
            profile.FatturaPaRegimeCode, null, null, null);

        // Complete for the mode CasaZen too, once the organization has its VAT number on its tax profile: nothing of the profile itself is missing.
        Assert.Empty(FiscalDocumentRules.MissingIssuerFields(issuer, profile.Regime, profile.FatturaPaRegimeCode, "12345678903", null));
        Assert.Equal(5, profile.PostalCode.Length);
        Assert.Equal(2, profile.Province.Length);
    }

    [Fact]
    public void RentLedgerComponents_FixedAdvance_TwelveMonthsOfRentPlusAdvance()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.RentLedgerComponents, DemoShowcaseCatalog.Scenarios);
        var example = Assert.Single(DemoShowcaseCatalog.RentLedgerComponentExamples);
        Assert.Equal(DemoShowcaseCatalog.Scenario.RentLedgerComponents, example.Scenario);
        Assert.Equal(12, example.Months);

        var components = RentLedgerLine.FixedContract(example.Rent, example.CondominiumAdvance);
        Assert.Equal(1_050m, RentLedgerLine.Sum(components));
    }

    [Fact]
    public void CondominiumCore_CasaA_SettlesTheYearWithoutMixingExtraordinaryIntoOrdinary()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.CondominiumCore, DemoShowcaseCatalog.Scenarios);
        var example = Assert.Single(DemoShowcaseCatalog.CondominiumCoreExamples);
        Assert.Equal(DemoShowcaseCatalog.Scenario.CondominiumCore, example.Scenario);
        Assert.Equal(6, example.FiscalStartMonth);
        var year = FiscalYear.ForStartYear(2024, example.FiscalStartMonth);
        Assert.Equal(new DateOnly(2024, 6, 1), year.Start);
        Assert.Equal(new DateOnly(2025, 5, 31), year.End);

        var settlement = Conguaglio.Compute(example.FinalAmount, example.Extraordinary, example.Prior, example.Paid);
        Assert.NotNull(settlement);
        Assert.Equal(example.ExpectedSettlement, settlement.Amount);
        Assert.Equal(Conguaglio.Direction.Debit, settlement.Direction);
        Assert.Equal(0m, example.Extraordinary);
    }

    [Fact]
    public void TenantSettlement_RecoverableMinusPostedAdvances_IsTheDebit()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.TenantCondominiumSettlement, DemoShowcaseCatalog.Scenarios);
        var example = Assert.Single(DemoShowcaseCatalog.TenantCondominiumSettlementExamples);
        var totals = TenantSettlementMath.Settle(example.RecoverableFinal, example.PriorBalance, example.AdvancesPosted);
        Assert.Equal(example.ExpectedSettlement, totals.Amount);
        Assert.Equal(TenantSettlementDirection.Debit, totals.Direction);
    }

    [Fact]
    public void TenantExpenseProposal_WithoutAYear_SplitsThePreventivoAndKeepsTheConsuntivo()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.TenantExpenseProposal, DemoShowcaseCatalog.Scenarios);
        var example = Assert.Single(DemoShowcaseCatalog.TenantExpenseProposalExamples);
        var proposal = TenantExpenseProposal.Resolve(
            false,
            null,
            null,
            null,
            new TenantExpenseProposal.Request(null, null, RentCadence.Monthly, example.PreviousConsuntivo, example.Preventivo, null));
        Assert.Equal(TenantExpenseProposal.Source.Statements, proposal.Source);
        Assert.Equal(example.ExpectedInstallment, proposal.InstallmentAmount);
        Assert.Equal(example.Installments, proposal.Installments);
        Assert.Equal(example.Preventivo, proposal.AnnualAmount);
        Assert.True(proposal.SettledAtConsuntivo);
        Assert.Equal(example.PreviousConsuntivo, proposal.PreviousConsuntivo);
    }

    [Fact]
    public void HistoricalImport_CasaA_MatchesToTheCent()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.CondominiumHistoricalImport, DemoShowcaseCatalog.Scenarios);
        var example = Assert.Single(DemoShowcaseCatalog.CondominiumHistoricalImportExamples);
        var settlement = Conguaglio.Compute(example.FinalAmount, example.Extraordinary, example.Prior, example.Payments);
        Assert.NotNull(settlement);
        Assert.Equal(example.ExpectedSettlement, settlement.Amount);
        var rows = OwnerInstallmentPlan.Generate(
            new DateOnly(2024, 6, 1), CondominiumInstallmentCadence.Monthly, example.Ordinary, example.Extraordinary, example.Prior);
        Assert.Equal(example.InstallmentCount, rows.Count);
        Assert.Equal(example.InstallmentTotal, rows.Sum(row => row.Total));
    }

    [Fact]
    public void FiscalDocumentsDirect_HasADraftWithoutNumber_AndAnIssuedDocumentWithIt_ForATestRecipient()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.FiscalDocumentsDirect, DemoShowcaseCatalog.Scenarios);
        var examples = DemoShowcaseCatalog.FiscalDocumentExamples;

        var draft = Assert.Single(examples, e => e.Status == nameof(FiscalDocumentStatus.Draft));
        Assert.Null(draft.Number);
        var issued = Assert.Single(examples, e => e.Status == nameof(FiscalDocumentStatus.Issued));
        Assert.Matches("^[0-9]{4}/[0-9]+$", issued.Number!);
        Assert.All(examples, e =>
        {
            Assert.StartsWith("TEST", e.RecipientName, StringComparison.Ordinal);
            Assert.True(e.TouristTax > 0m && e.TouristTax < e.Total);
            Assert.True(StayCurrency.IsSupported(e.Currency));
        });
        Assert.Equal("FiscalDocument", TestDataEntities.FiscalDocument);
    }

    /// <summary>
    /// E11/F01/US01/T03: the Swiss demo documents are a registered issuer (a valid UID, TEST) and one that is not, for a TEST guest; with the shipped tax
    /// rules the invoice is exact to the cent (3.8% on the stay and the cleaning, 8.1% on the extra, the tourist tax outside) and the receipt has no VAT.
    /// </summary>
    [Fact]
    public void SwissFiscalDocument_TheExamplesAreValidAndExactToTheCent()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.SwissFiscalDocument, DemoShowcaseCatalog.Scenarios);
        var examples = DemoShowcaseCatalog.SwissFiscalDocumentExamples;
        var invoice = Assert.Single(examples, e => e.Regime == DocumentRegime.SwissVatRegistered);
        var receipt = Assert.Single(examples, e => e.Regime == DocumentRegime.SwissNotRegistered);
        Assert.True(Casazen.Core.Regulatory.SwissUid.IsValid(invoice.SwissVatNumber));
        Assert.Null(receipt.SwissVatNumber);
        Assert.All(examples, e => Assert.StartsWith("TEST", e.RecipientName, StringComparison.Ordinal));

        var resolver = Casazen.Tests.Unit.Services.TaxRuleCatalogs.Resolver();
        foreach (var example in examples)
        {
            var rule = resolver.Resolve("CH", example.Regime, StayVatTreatment.Standard, CleaningFeeTreatment.FollowsStay, new DateOnly(2026, 11, 18));
            var lines = new[]
            {
                (example.Stay, FiscalLineType.Accommodation),
                (example.Cleaning, FiscalLineType.Cleaning),
                (example.Extra, FiscalLineType.ExtraService),
                (example.TouristTax, FiscalLineType.TouristTax),
            }.Select(l => new FiscalDocumentGrossLine("TEST", 1m, l.Item1, rule.RateOf(l.Item2).Percent, rule.RateOf(l.Item2).NatureCode, l.Item2)).ToList();
            var amounts = FiscalDocumentTotals.FromGross(lines, rule.StampDuty);
            Assert.Equal(736.00m, amounts.Total);
            Assert.Equal(0m, amounts.StampDuty);
            Assert.Equal(example == invoice ? 27.89m : 0m, amounts.VatAmount);
        }
    }

    /// <summary>
    /// E17/F01/US01: the demo documents of the owners are a receipt of two private co-owners (shares adding up to 100, the stamp duty of 2.00 above 77.47 with
    /// the shipped rule of a private person, the stamp reference TEST) and the invoice of a company (VAT with the shipped ordinary rule, its own sezionale), the
    /// cleaning billed apart by the agency; every series fits the 10 characters of a series and names a TEST owner.
    /// </summary>
    [Fact]
    public void OwnerIssuerDocuments_TheExamplesAreValid()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.OwnerIssuerDocuments, DemoShowcaseCatalog.Scenarios);
        var examples = DemoShowcaseCatalog.OwnerIssuerDocumentExamples;
        var receipt = Assert.Single(examples, e => e.Regime == DocumentRegime.PrivatePerson);
        var invoice = Assert.Single(examples, e => e.Regime == DocumentRegime.VatOrdinary);
        Assert.All(examples, e => Assert.StartsWith("TEST", e.OwnerName, StringComparison.Ordinal));
        Assert.All(examples, e => Assert.Equal(100m, e.CoOwnerShares.Sum()));
        Assert.All(examples, e => Assert.True(Casazen.Core.Services.FiscalNumberFormat.SeriesFor(e.Series, new DateOnly(2026, 11, 4)).Length <= Casazen.Core.Services.FiscalNumberFormat.SeriesMaxLength));
        Assert.Equal(2, receipt.CoOwnerShares.Count);
        Assert.StartsWith("TEST", receipt.StampDutyReference, StringComparison.Ordinal);
        Assert.True(invoice.CleaningByTheAgency);

        var resolver = Casazen.Tests.Unit.Services.TaxRuleCatalogs.Resolver();
        foreach (var example in examples)
        {
            var rule = resolver.Resolve("IT", example.Regime, StayVatTreatment.Standard, CleaningFeeTreatment.FollowsStay, new DateOnly(2026, 11, 4));
            var lines = new[] { (example.Stay, FiscalLineType.Accommodation), (example.TouristTax, FiscalLineType.TouristTax) }
                .Concat(example.CleaningByTheAgency ? Array.Empty<(decimal, FiscalLineType)>() : new[] { (example.Cleaning, FiscalLineType.Cleaning) })
                .Select(l => new FiscalDocumentGrossLine("TEST", 1m, l.Item1, rule.RateOf(l.Item2).Percent, rule.RateOf(l.Item2).NatureCode, l.Item2))
                .ToList();
            var amounts = FiscalDocumentTotals.FromGross(lines, rule.StampDuty);
            if (example == receipt)
            {
                Assert.Equal(Casazen.Core.Options.FiscalDocumentKind.Receipt, rule.DocumentKind);
                Assert.Equal((362.00m, 0m, 2.00m), (amounts.Total, amounts.VatAmount, amounts.StampDuty));
            }
            else
            {
                Assert.Equal(Casazen.Core.Options.FiscalDocumentKind.Invoice, rule.DocumentKind);
                Assert.Equal(312.00m, amounts.Total);
                Assert.True(amounts.VatAmount > 0m);
            }
        }
    }

    /// <summary>
    /// E17/F01/US02/T03: the demo invoice the SDI rejected is for a TEST company, has a number of the series format and an official code of the SDI list whose reason in plain words is a text of its
    /// own (never the generic one).
    /// </summary>
    [Fact]
    public void SdiRejectedInvoice_TheExampleIsATestInvoiceRejectedWithAnOfficialCode()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.SdiRejectedInvoice, DemoShowcaseCatalog.Scenarios);
        var example = Assert.Single(DemoShowcaseCatalog.SdiRejectedInvoiceExamples);

        Assert.StartsWith("TEST", example.RecipientName, StringComparison.Ordinal);
        Assert.Matches("^[0-9]{4}/[0-9]+$", example.Number);
        Assert.True(example.Total > 0m);
        Assert.Equal(example.ErrorCode, Casazen.Core.Services.SdiRejectionReasons.Normalize(example.ErrorCode));
        Assert.NotEqual(Casazen.Core.Services.SdiRejectionReasons.GenericKey, Casazen.Core.Services.SdiRejectionReasons.KeyOf(example.ErrorCode));
    }

    [Fact]
    public void StaffIntegrations_ShowHealthyAndActionableChecks()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.StaffIntegrations, DemoShowcaseCatalog.Scenarios);
        var checks = DemoShowcaseCatalog.StaffChecks;
        Assert.All(checks, c => Assert.Equal(DemoShowcaseCatalog.Scenario.StaffIntegrations, c.Scenario));
        Assert.Contains(checks, c => c.Status == "healthy" && c.Description is null);
        Assert.Contains(checks, c => c.Status == "degraded" && c.Name == "einvoicing" && c.Description is not null);
        Assert.Equal(checks.Count, checks.Select(c => c.Name).Distinct().Count());
    }

    [Fact]
    public void StaffConsole_WorkspacesShowDifferentSubscriptionsAndMatchInternalInvoices()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.StaffConsole, DemoShowcaseCatalog.Scenarios);
        var workspaces = DemoShowcaseCatalog.StaffWorkspaces;
        Assert.Contains(workspaces, w => w.Subscription == SubscriptionStatus.Active && w.Plan == PlanTier.Agency);
        Assert.Contains(workspaces, w => w.Subscription == SubscriptionStatus.None);
        Assert.All(workspaces, w =>
        {
            Assert.StartsWith("TEST", w.Name, StringComparison.Ordinal);
            Assert.Contains(DemoShowcaseCatalog.PlatformInvoices, i => i.Customer == w.Name);
        });
    }

    [Fact]
    public void PlanCatalogV38_ShowsTheNamesOfThePriceListAndMarksTheOldPlans()
    {
        Assert.All(DemoShowcaseCatalog.PlanCatalogV38Examples, example =>
            Assert.Equal((example.DisplayName, example.Legacy),
                (Casazen.Core.Billing.Services.PlanCatalogV38.DisplayName(example.Tier), Casazen.Core.Billing.Services.PlanCatalogV38.IsLegacy(example.Tier))));
        Assert.Contains(DemoShowcaseCatalog.PlanCatalogV38Examples, e => e.DisplayName == "Host Base");
        Assert.Contains(DemoShowcaseCatalog.PlanCatalogV38Examples, e => e.DisplayName == "Agency Base");
    }

    [Fact]
    public void AdministrationRedesign_TemplatesMatchTheRestOfTheShowcase()
    {
        Assert.Equal(
            DemoShowcaseCatalog.PropertyOwnerships.Count(o => o.Scenario == DemoShowcaseCatalog.Scenario.OwnerShares),
            DemoShowcaseCatalog.OwnerListShareExamples.Count);
        var totals = Assert.Single(DemoShowcaseCatalog.PaymentLedgerTotalExamples);
        Assert.Equal(DemoShowcaseCatalog.PaymentLedgerExamples.Count, totals.Lines);
        Assert.Equal(DemoShowcaseCatalog.PaymentLedgerExamples.Sum(l => l.Gross), totals.Paid + totals.ToCollect);
        Assert.All(DemoShowcaseCatalog.OrgOverviewDetailExamples, e =>
        {
            Assert.StartsWith("TEST", e.PropertyName, StringComparison.Ordinal);
            Assert.NotEmpty(e.Missing);
        });
        Assert.All(DemoShowcaseCatalog.MemberLastAccessExamples, e => Assert.Contains(DemoShowcaseCatalog.StaffMembers, m => m.Key == e.StaffKey));
    }

    [Fact]
    public void PortalLayouts_TemplatesMatchTheRestOfTheShowcase()
    {
        var net = Assert.Single(DemoShowcaseCatalog.OwnerBookingNetExamples);
        var summary = Assert.Single(DemoShowcaseCatalog.OwnerPortalSummaryExamples);
        Assert.Equal(net.PropertyKey, summary.PropertyKey);
        Assert.Equal(net.OwnerName, summary.OwnerName);
        Assert.Equal(net.Stay + net.ChannelCommission + net.AgencyCommission + net.Costs, summary.StatementNet);
        Assert.True(summary.PaidAmount < summary.StatementNet, "the transfer is after the withholding, so below the net");
        Assert.All(DemoShowcaseCatalog.OwnerOwnStayExamples, stay =>
        {
            Assert.Equal(summary.OwnerName, stay.OwnerName);
            Assert.InRange(stay.Nights, 1, 30);
        });
        Assert.Equal(
            ["downloaded", "new", "read"],
            DemoShowcaseCatalog.OwnerDocumentReadExamples.Select(d => d.ReaderState).Order(StringComparer.Ordinal));
        Assert.All(DemoShowcaseCatalog.OwnerDocumentReadExamples, d => Assert.Equal("DOCUMENTO DI TEST", d.FileText));
        Assert.All(
            DemoShowcaseCatalog.SupplierSearchExamples.Select(e => e.SupplierKey).Concat(DemoShowcaseCatalog.SupplierSettingsChangeExamples.Select(e => e.SupplierKey)),
            key => Assert.Contains(DemoShowcaseCatalog.Suppliers, s => s.Key == key));
        Assert.Equal(
            [Casazen.Core.Search.SearchTypes.SupplierClient, Casazen.Core.Search.SearchTypes.SupplierService],
            DemoShowcaseCatalog.SupplierSearchExamples.Select(e => e.ResultType).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void StaffConsoleRedesign_TemplatesUseTheShowcaseWorkspacesAndEveryActivationState()
    {
        Assert.All(DemoShowcaseCatalog.StaffLongRentInternalExamples, e => Assert.Contains(DemoShowcaseCatalog.StaffWorkspaces, w => w.Name == e.Workspace));
        Assert.Contains(DemoShowcaseCatalog.StaffLongRentInternalExamples, e => e.LongRentInternal);
        Assert.Equal(["ai-api-key", "openapi-token"], DemoShowcaseCatalog.StaffSecretDateExamples.Select(e => e.Secret).Order(StringComparer.Ordinal));
        Assert.Equal(2, DemoShowcaseCatalog.StaffNavCountsExample.InvoicesToCheck);
        Assert.Equal("cleaning", DemoShowcaseCatalog.StaffSupplierCrmExample.Category);
        Assert.StartsWith("TEST", DemoShowcaseCatalog.StaffCrmExample.Name, StringComparison.Ordinal);
        Assert.EndsWith("@example.org", DemoShowcaseCatalog.StaffCrmExample.Email, StringComparison.Ordinal);
        Assert.Equal(
            [Casazen.Core.Platform.Contracts.WorkspaceActivationStates.NoProperty, Casazen.Core.Platform.Contracts.WorkspaceActivationStates.ChannelsToConnect,
                Casazen.Core.Platform.Contracts.WorkspaceActivationStates.ToComplete, Casazen.Core.Platform.Contracts.WorkspaceActivationStates.Active],
            DemoShowcaseCatalog.StaffDashboardExamples.Select(e => e.ActivationState));
        Assert.Matches("^20[0-9]{2}-(0[1-9]|1[0-2])$", DemoShowcaseCatalog.StaffPanelDataExample.CommissionPeriod);
        Assert.All(DemoShowcaseCatalog.StaffDashboardExamples, e => Assert.StartsWith("TEST", e.Name, StringComparison.Ordinal));
    }

    [Fact]
    public void PlatformFiscalAutomation_ShowsSubscriptionDeliveryAndCommissionRejection()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.PlatformFiscalAutomation, DemoShowcaseCatalog.Scenarios);
        Assert.Collection(DemoShowcaseCatalog.PlatformInvoices,
            subscription => Assert.Equal(("subscription", "delivered"), (subscription.Kind, subscription.Status)),
            commission => Assert.Equal(("commission", "00311"), (commission.Kind, commission.ErrorCode)),
            draft => Assert.Equal(("manual", "review", ""), (draft.Kind, draft.Status, draft.Number)));
    }

    [Fact]
    public void PlatformChargeInvoices_ShowEveryPaidStripeChargeWithItsOrigin()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.PlatformChargeInvoices, DemoShowcaseCatalog.Scenarios);
        var examples = DemoShowcaseCatalog.PlatformChargeInvoiceExamples;

        Assert.Equal(
            [Casazen.Core.Fiscal.PlatformInvoiceOrigins.Subscription, Casazen.Core.Fiscal.PlatformInvoiceOrigins.AiCredit,
                Casazen.Core.Fiscal.PlatformInvoiceOrigins.SdiCredit, Casazen.Core.Fiscal.PlatformInvoiceOrigins.Concordato,
                Casazen.Core.Fiscal.PlatformInvoiceOrigins.LeaseRegistration],
            examples.Select(example => example.Origin).ToArray());
        Assert.All(examples, example =>
        {
            Assert.StartsWith("TEST", example.Customer, StringComparison.Ordinal);
            Assert.StartsWith("TEST", example.StripeNumber, StringComparison.Ordinal);
            Assert.Contains(DemoShowcaseCatalog.StaffWorkspaces, workspace => workspace.Name == example.Customer);
        });
    }

    [Fact]
    public void SubscriptionInAppPayments_ShowOpenInvoicesWithAndWithoutASavedTestCard()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.SubscriptionInAppPayments, DemoShowcaseCatalog.Scenarios);
        var examples = DemoShowcaseCatalog.SubscriptionPaymentExamples;

        Assert.Contains(examples, example => example.CardLast4 is null);
        Assert.Contains(examples, example => example.Overdue);
        Assert.All(examples, example =>
        {
            Assert.StartsWith("TEST", example.Customer, StringComparison.Ordinal);
            Assert.StartsWith("TEST", example.StripeNumber, StringComparison.Ordinal);
            Assert.True(example.AmountDue > 0);
            Assert.True(example.CardLast4 is null or "4242");
            Assert.Contains(DemoShowcaseCatalog.StaffWorkspaces, workspace => workspace.Name == example.Customer);
        });
    }

    [Fact]
    public void DesignPartnerProgram_ShowsTheAgreedThirtyPercentOnTheBaseOfferAndPackages()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.DesignPartnerProgram, DemoShowcaseCatalog.Scenarios);
        var example = Assert.Single(DemoShowcaseCatalog.DesignPartnerExamples);

        Assert.StartsWith("TEST", example.Code, StringComparison.Ordinal);
        Assert.Equal(example.Code, DesignPartner.Normalize(example.Code));
        Assert.Contains(DemoShowcaseCatalog.StaffWorkspaces, workspace => workspace.Name == example.Customer);
        var signup = new CommercialSignup
        {
            Catalog = CommercialCatalogs.Base31,
            Profile = "agency",
            AgencyName = example.Customer,
            PlanTier = "Agency",
            Rooms = example.Homes,
            Addons = [CommercialAddon.Ai, CommercialAddon.Sdi],
            VatCount = example.VatNumbers,
            PartnerCode = example.Code,
        };
        Assert.Equal(example.ListMonthly, Base31Offer.Total(signup));
        Assert.Equal(example.PartnerMonthly, Base31Offer.DiscountedTotal(signup));
    }

    [Fact]
    public void SdiChannelChoice_OneTestOrgSendsWithCasazen_AndOneWithItsOwnService_ForWhichNothingIsCounted()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.SdiChannelChoice, DemoShowcaseCatalog.Scenarios);
        var examples = DemoShowcaseCatalog.SdiChannelExamples;

        Assert.Equal([SdiChannel.CasaZen, SdiChannel.Own], examples.Select(example => example.Channel).ToArray());
        Assert.All(examples, example => Assert.StartsWith("TEST", example.OrgName, StringComparison.Ordinal));
        Assert.All(examples, example => Assert.InRange(example.Accepted, 0, example.Attempts));
        Assert.True(examples.Single(example => example.Channel == SdiChannel.CasaZen).Attempts > 0);
        Assert.Equal(0, examples.Single(example => example.Channel == SdiChannel.Own).Attempts);
    }

    [Fact]
    public void SupplierInvoicing_OnlyBusinessAndProIncludeDelegatedSending()
    {
        var invoices = DemoShowcaseCatalog.PaidInvoices;
        Assert.Equal(2, invoices.Select(x => x.Request).Distinct().Count());
        Assert.Contains(invoices, x => x.Status == "manual" && x.AmountCents == 22000);
        Assert.Contains(invoices, x => x.Status == "rejected");
        var examples = DemoShowcaseCatalog.SupplierInvoicingExamples;
        var defaults = new Casazen.Core.Entities.WorkspaceSdiConfiguration();
        Assert.All(examples, example => Assert.StartsWith("TEST", example.OrgName, StringComparison.Ordinal));
        Assert.Equal(
            [("free", SdiChannel.Own, 0), ("smart", SdiChannel.Own, 0),
                ("business", SdiChannel.CasaZen, defaults.SupplierBusinessDocuments),
                ("pro", SdiChannel.CasaZen, defaults.SupplierProDocuments)],
            examples.Select(example => (example.Plan, example.Channel, example.MonthlyDocuments)).ToArray());
    }

    [Fact]
    public void SupplierServiceGuarantee_MarketplaceServicesCarryTenPercent_KeptByCasazenOnARefund_AndAnInvitedSupplierNone()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.SupplierServiceGuarantee, DemoShowcaseCatalog.Scenarios);
        var examples = DemoShowcaseCatalog.ServiceGuaranteeExamples;

        Assert.All(examples, example => Assert.StartsWith("TEST", example.PayerName, StringComparison.Ordinal));
        Assert.All(examples.Where(example => example.Marketplace), example => Assert.Equal(decimal.Round(example.SupplierPrice * 0.10m, 2), example.Guarantee));
        Assert.All(examples.Where(example => !example.Marketplace), example => Assert.Equal(0m, example.Guarantee));
        Assert.All(examples, example => Assert.InRange(example.Refund, 0m, example.SupplierPrice));
        var refunded = examples.Single(example => example.Outcome == DemoServiceGuaranteeOutcome.PartlyRefunded);
        Assert.True(refunded.Marketplace && refunded.Refund > 0m && refunded.Refund < refunded.SupplierPrice);
        Assert.Equal(
            [DemoServiceGuaranteeOutcome.PartlyRefunded, DemoServiceGuaranteeOutcome.ConfirmedOk, DemoServiceGuaranteeOutcome.NoGuarantee],
            examples.Select(example => example.Outcome).ToArray());
    }

    /// <summary>
    /// E17/F01/US03: the demo self-billed invoice is the TEST owner company's, the cedente a TEST portal abroad (never Italy), and the commissions of the month add up to its taxable
    /// amount, the VAT being integrated on top at the rate of the shipped settings (22): 200.50 and 44.11.
    /// </summary>
    [Fact]
    public void SelfBilling_TheExampleIsValid()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.SelfBilling, DemoShowcaseCatalog.Scenarios);
        var example = Assert.Single(DemoShowcaseCatalog.SelfBillingExamples);
        Assert.StartsWith("TEST", example.HolderName, StringComparison.Ordinal);
        Assert.StartsWith("TEST", example.PortalName, StringComparison.Ordinal);
        Assert.Equal(2, example.PortalCountry.Length);
        Assert.NotEqual(FiscalDocumentRules.Italy, example.PortalCountry);

        var settings = SelfBillingRig.Shipped();
        var amounts = FiscalDocumentTotals.FromNet(
            example.Commissions.Select(c => new FiscalDocumentNetLine("TEST", 1m, c, settings.VatRatePercent, null, FiscalLineType.Commission)).ToList(),
            null);
        Assert.Equal((200.50m, 44.11m, 244.61m), (amounts.TaxableBase, amounts.VatAmount, amounts.Total));
    }

    /// <summary>
    /// FIX/BE-TD17-CORRECTION: the demo self-billed invoice the SDI rejected is the TEST owner company's TD17 of the demo month (the same total), from a TEST portal abroad, has a number of the TD17 series
    /// and an official code of the SDI list whose reason in plain words is a text of its own (never the generic one).
    /// </summary>
    [Fact]
    public void SelfBillingCorrection_TheExampleIsATestTd17RejectedWithAnOfficialCode()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.SelfBillingCorrection, DemoShowcaseCatalog.Scenarios);
        var example = Assert.Single(DemoShowcaseCatalog.SelfBillingCorrectionExamples);
        var invoice = Assert.Single(DemoShowcaseCatalog.SelfBillingExamples);

        Assert.StartsWith("TEST", example.HolderName, StringComparison.Ordinal);
        Assert.StartsWith("TEST", example.PortalName, StringComparison.Ordinal);
        Assert.Matches("^TD17-[0-9]{4}/[0-9]+$", example.Number);
        Assert.Equal((invoice.HolderName, invoice.PortalName), (example.HolderName, example.PortalName));

        var settings = SelfBillingRig.Shipped();
        var amounts = FiscalDocumentTotals.FromNet(
            invoice.Commissions.Select(c => new FiscalDocumentNetLine("TEST", 1m, c, settings.VatRatePercent, null, FiscalLineType.Commission)).ToList(),
            null);
        Assert.Equal(amounts.Total, example.Total);
        Assert.Equal(example.ErrorCode, Casazen.Core.Services.SdiRejectionReasons.Normalize(example.ErrorCode));
        Assert.NotEqual(Casazen.Core.Services.SdiRejectionReasons.GenericKey, Casazen.Core.Services.SdiRejectionReasons.KeyOf(example.ErrorCode));
    }

    [Fact]
    public void SelfBillingClosedNotDue_TheExampleIsTheDemoReplacementClosedWithAKnownReason()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.SelfBillingClosedNotDue, DemoShowcaseCatalog.Scenarios);
        var example = Assert.Single(DemoShowcaseCatalog.SelfBillingClosedExamples);
        var rejected = Assert.Single(DemoShowcaseCatalog.SelfBillingCorrectionExamples);

        Assert.StartsWith("TEST", example.HolderName, StringComparison.Ordinal);
        Assert.StartsWith("TEST", example.PortalName, StringComparison.Ordinal);
        Assert.Matches("^TD17-[0-9]{4}/[0-9]+$", example.Number);
        Assert.Equal((rejected.Number, rejected.HolderName, rejected.PortalName), (example.Number, example.HolderName, example.PortalName));
        Assert.Equal(example.Reason, Casazen.Core.Services.SelfBillingCloseReasons.Normalize(example.Reason));
    }

    [Fact]
    public void OwnerTaxChecks_TheExamplesAreWhatTheChecksAnswer()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.OwnerTaxChecks, DemoShowcaseCatalog.Scenarios);
        var rules = new ShortStayFiscalOptions();
        var day = new DateOnly(2026, 11, 15);
        var units = DemoShowcaseCatalog.OwnerUnitsExamples;
        Assert.All(units, e => Assert.StartsWith("TEST", e.OwnerName, StringComparison.Ordinal));
        var under = Assert.Single(units, e => e.Key == "due-unita-privato");
        var over = Assert.Single(units, e => e.Key == "tre-unita-impresa-presunta");
        Assert.False(OwnerTaxRules.CheckUnits(Guid.NewGuid(), OwnerEntityKind.NaturalPerson, OwnerTaxRegime.Private, under.ManagedUnits, under.ExternalUnits, day, rules).PresumedBusiness);
        Assert.True(OwnerTaxRules.CheckUnits(Guid.NewGuid(), OwnerEntityKind.NaturalPerson, OwnerTaxRegime.Private, over.ManagedUnits, over.ExternalUnits, day, rules).PresumedBusiness);
        Assert.InRange(over.ExternalUnits, 1, PropertyOwner.ExternalShortLetUnitsMax);

        var tenants = DemoShowcaseCatalog.CompanyTenantExamples;
        Assert.All(tenants, e => Assert.StartsWith("TEST", e.OwnerName, StringComparison.Ordinal));
        Assert.All(tenants, e => Assert.StartsWith("TEST", e.TenantName, StringComparison.Ordinal));
        var pending = Assert.Single(tenants, e => e.Decision is null);
        Assert.Null(pending.Reason);
        var decided = Assert.Single(tenants, e => e.Decision is not null);
        Assert.Equal(ShortLetTaxRegime.NotShortLet, decided.Decision);
        Assert.StartsWith("TEST", decided.Reason, StringComparison.Ordinal);
        Assert.InRange(decided.Reason!.Length, 1, ShortLetTaxDecision.ReasonMaxLength);
    }

    [Fact]
    public void CleaningRecharge_TheExamplesAreTestOnesOnTheFlatRateAndOnTheActualCost()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.CleaningRecharge, DemoShowcaseCatalog.Scenarios);
        var examples = DemoShowcaseCatalog.CleaningRechargeExamples;
        Assert.Equal(examples.Count, examples.Select(e => e.Key).Distinct(StringComparer.Ordinal).Count());
        Assert.All(examples, e => Assert.StartsWith("TEST", e.OwnerName, StringComparison.Ordinal));
        Assert.All(examples, e => Assert.StartsWith("TEST", e.Cleaner, StringComparison.Ordinal));
        Assert.All(examples, e => Assert.True(e.MandateFlatRate > 0m && (e.RequestAmount is null || e.RequestAmount > 0m)));
        Assert.Single(examples, e => e.Mode == CleaningRechargeMode.FlatRate);
        Assert.Single(examples, e => e.Mode == CleaningRechargeMode.ActualCost && e.RequestAmount is not null);
        Assert.Single(examples, e => e.Mode == CleaningRechargeMode.ActualCost && e.RequestAmount is null);
    }

    /// <summary>
    /// FIX/BE-CLEANING-VAT: the demo answers to the question of the VAT of a cleaning company are TEST companies with the three answers, «Non lo so» is never remembered for the
    /// company, and every «Sì» has a standard rate in the table on the day of its cleaning (the showcase never shows a «Sì» the API would refuse): the Swiss 8.1 and the Italian 22.
    /// </summary>
    [Fact]
    public void CleaningVat_TheExamplesAreTestCompaniesWithTheThreeAnswersAndARateOfTheTable()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.CleaningVat, DemoShowcaseCatalog.Scenarios);
        var examples = DemoShowcaseCatalog.CleaningVatExamples;
        Assert.Equal(examples.Count, examples.Select(e => e.Key).Distinct(StringComparer.Ordinal).Count());
        Assert.All(examples, e => Assert.StartsWith("TEST", e.Company, StringComparison.Ordinal));
        Assert.All(examples, e => Assert.True(e.Gross > 0m));
        Assert.Equal(Enum.GetValues<CleaningSupplierVat>().Order(), examples.Select(e => e.Answer).Distinct().Order());
        Assert.DoesNotContain(examples, e => e.RememberForCompany && e.Answer == CleaningSupplierVat.Unknown);
        Assert.Equal(
            [8.1m, 22m],
            examples.Where(e => e.Answer == CleaningSupplierVat.Applied).Select(e => VatRates.Find(e.Country, VatRateKind.Standard, e.CleaningDate)!.Percent).Order());
    }

    [Fact]
    public void OwnerSettlement_TheExamplesAreWhatTheRulesAnswer()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.OwnerSettlementRules, DemoShowcaseCatalog.Scenarios);
        var examples = DemoShowcaseCatalog.OwnerSettlementExamples;
        Assert.Contains(DemoShowcaseCatalog.Scenario.OwnerSettlementPolicies, DemoShowcaseCatalog.Scenarios);
        Assert.Contains(examples, e => e.Scenario == DemoShowcaseCatalog.Scenario.OwnerSettlementPolicies);
        Assert.Contains(examples, e => e.WithholdingOnCommissions == SettlementTaxTreatment.Exclude);
        Assert.Contains(examples, e => e.CommissionsIn == SettlementDocumentTarget.None);
        foreach (var example in examples)
        {
            Assert.StartsWith("TEST", example.Property, StringComparison.Ordinal);
            var rule = new PropertySettlementRule
            {
                Channels = SettlementChannels.Format([example.Channel]),
                ValidFrom = new DateOnly(2026, 1, 1),
                ManagerPercent = example.ManagerPercent,
                DeductChannelCommission = example.CommissionsIn != SettlementDocumentTarget.None,
                CommissionsBorneBy = example.CommissionsIn == SettlementDocumentTarget.None ? SettlementParty.Owner : SettlementParty.PropertyManager,
                WithholdingOnCommissions = example.WithholdingOnCommissions,
                CommissionsIn = example.CommissionsIn,
                ChannelCommissionVatPercent = example.ChannelCommissionVatPercent,
            };
            var stay = new SettlementStay(
                example.Channel, new DateOnly(2026, 10, 10), new DateOnly(2026, 10, 12), new DateOnly(2026, 9, 1), 2, example.Gross, 0m, example.ChannelCommission);

            var outcome = OwnerSettlementRules.Split(rule, stay, []);

            Assert.Equal(example.ManagerCommission, outcome.ManagerCommission);
            Assert.Equal(example.OwnerShare, outcome.OwnerShare);
            Assert.Equal(example.WithholdingBase, outcome.WithholdingBase);
        }
    }

    [Fact]
    public void PayoutFacts_TheExamplesAreWhatTheRulesAnswer()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.PayoutFacts, DemoShowcaseCatalog.Scenarios);
        var settings = new PayoutFactSettings(new ShortStayFiscalOptions().MaxStayNights, PayoutFactRules.PortalsOf(["Airbnb"]), true, true);
        var examples = DemoShowcaseCatalog.PayoutFactsExamples;
        Assert.Contains(examples, e => e.Reason == PayoutStayReasons.InBase);
        Assert.Contains(examples, e => e.Reason == OwnerWithholdingRules.AlreadyWithheldByPortal);
        Assert.Contains(examples, e => e.Reason == OwnerWithholdingRules.NoCollectionOrIntervention);
        foreach (var example in examples)
        {
            Assert.StartsWith("TEST", example.OwnerName, StringComparison.Ordinal);
            Assert.True(example.Gross > 0m && example.TouristTax >= 0m);
            var treatment = new StayShortLetTreatment(Guid.NewGuid(), true, ShortLetTreatmentReasons.ShortLet, false, false, null, null);
            var stay = new PayoutStayInput(
                Guid.NewGuid(), Guid.NewGuid(), example.Channel, true, true, new DateOnly(2026, 10, 10), new DateOnly(2026, 10, 12), 100m, "EUR", example.Gross,
                example.TouristTax, example.PostedFromPayments, false, true, example.AccountHolder, false, true, treatment);
            Assert.Equal(example.Reason, PayoutFactRules.EvaluateStay(stay, settings).Reason);
        }
    }

    /// <summary>
    /// E18/F01/US02: the demo lines of the year-end files are TEST ones and say what the rules say: the withholding of a Certificazione Unica record is the rate of the portals on its
    /// base to the cent (⚖ I6: the record of the signatory and the one of a co-owner on its own name are the two ways of the same mandate), the 770 line is the one of the record of the
    /// signatory and the F24 paid settles it, the contracts the agency did not withhold on are the stays of the demo payout the facts put outside the base and carry no withholding,
    /// and the tourist tax of the comune owed more than it was remitted is still to pay.
    /// </summary>
    [Fact]
    public void TaxReportingYearEnd_TheExamplesAreTestOnesAndSayWhatTheRulesSay()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.TaxReportingYearEnd, DemoShowcaseCatalog.Scenarios);
        var examples = DemoShowcaseCatalog.YearEndExportExamples;
        Assert.Equal(examples.Count, examples.Select(e => e.Key).Distinct(StringComparer.Ordinal).Count());
        var rate = new ShortStayFiscalOptions().OtaWithholdingRate;

        var records = examples.Where(e => e.File == DemoYearEndFile.Cu).ToList();
        var signatory = Assert.Single(records, e => e.Detail == CuAttributions.Signatory);
        Assert.Single(records, e => e.Detail == CuAttributions.Share);
        Assert.All(records, e =>
        {
            Assert.StartsWith("TEST", e.Subject, StringComparison.Ordinal);
            Assert.Equal(decimal.Round(e.Base!.Value * rate, 2, MidpointRounding.AwayFromZero), e.Due);
        });

        var line770 = Assert.Single(examples, e => e.File == DemoYearEndFile.Tax770);
        Assert.Equal(signatory.Base, line770.Base);
        Assert.Equal(signatory.Due, line770.Due);
        Assert.Equal(line770.Due, line770.Settled);

        var contracts = examples.Where(e => e.File == DemoYearEndFile.Contracts).ToList();
        Assert.Equal(2, contracts.Count);
        Assert.All(contracts, contract =>
        {
            Assert.StartsWith("TEST", contract.Subject, StringComparison.Ordinal);
            Assert.Equal(0m, contract.Due);
            Assert.Contains(DemoShowcaseCatalog.PayoutFactsExamples, stay => stay.OwnerName == contract.Subject && stay.Gross == contract.Base && stay.Reason == contract.Detail);
        });
        Assert.Contains(contracts, c => c.Detail == OwnerWithholdingRules.AlreadyWithheldByPortal);
        Assert.Contains(contracts, c => c.Detail == OwnerWithholdingRules.NoCollectionOrIntervention);

        var tax = Assert.Single(examples, e => e.File == DemoYearEndFile.TouristTax);
        Assert.Null(tax.Base);
        Assert.Equal(TouristTaxSummaryStatus.ToPay, TouristTaxSummaryRules.StatusOf((long)(tax.Due * 100m), (long)(tax.Settled!.Value * 100m)));
    }

    [Fact]
    public void PaymentLedger_HasACardLineWithFeeAndNet_ACashLine_AndAChannelLineWithoutGuesses()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.PaymentLedger, DemoShowcaseCatalog.Scenarios);
        var lines = DemoShowcaseCatalog.PaymentLedgerExamples;

        var card = Assert.Single(lines, l => l.Kind == nameof(PaymentLedgerKind.Card));
        Assert.Equal(card.Gross, card.ProviderFee + card.Net);
        Assert.Single(lines, l => l.Kind == nameof(PaymentLedgerKind.Cash) && l.ProviderFee is null && l.Net is null);
        var channel = Assert.Single(lines, l => l.Kind == nameof(PaymentLedgerKind.Ota));
        Assert.Null(channel.ProviderFee);
        Assert.Equal(nameof(PaymentLedgerCollector.Channel), channel.CollectedBy);
        Assert.All(lines, l => Assert.True(Enum.TryParse<PaymentLedgerCollector>(l.CollectedBy, out _)));
    }

    [Fact]
    public void AdministratorStatementPdf_ProposesTheYearAndDoesNotChargeExtraordinaryByItself()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.AdministratorStatementPdf, DemoShowcaseCatalog.Scenarios);
        var example = Assert.Single(DemoShowcaseCatalog.AdministratorStatementPdfExamples);
        Assert.True(AdministratorStatementReader.TryRead(example.Text, 6, out var proposal, out _));
        Assert.NotNull(proposal);
        Assert.Equal(example.Label, proposal.Label);
        Assert.Equal(example.Ordinary, proposal.Ordinary);
        Assert.Equal(example.Extraordinary, proposal.Extraordinary);
        Assert.Contains("millesimi", proposal.NotExtracted);
        var extraordinary = ExpenseClassification.Apply(
            CondominiumExpenseNature.Extraordinary, example.Extraordinary, null, null, ExpenseClassificationSource.Document, proposal.Confidence);
        Assert.False(extraordinary.ChargesTenantAutomatically);
    }

    [Fact]
    public void LandlordBankLink_HasTemplateData_ThatIsNotABankNumber()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.LandlordBankLink, DemoShowcaseCatalog.Scenarios);
        var house = Assert.Single(
            DemoShowcaseCatalog.Properties,
            p => p.Scenarios.Contains(DemoShowcaseCatalog.Scenario.LandlordBankLink));
        Assert.Equal(RentalMode.Long, house.Mode);
        Assert.Contains("TEST", DemoShowcaseCatalog.BankLinkAccountId, StringComparison.Ordinal);
        Assert.StartsWith("fca_", DemoShowcaseCatalog.BankLinkAccountId, StringComparison.Ordinal);
        Assert.DoesNotContain("IT", DemoShowcaseCatalog.BankLinkAccountId, StringComparison.Ordinal);
    }

    [Fact]
    public void TenantMaintenance_TheDemoRequestWaitsAndIsNotPaid()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.TenantMaintenanceRequest, DemoShowcaseCatalog.Scenarios);
        var example = Assert.Single(DemoShowcaseCatalog.LeaseMaintenanceExamples);
        Assert.Equal(DemoShowcaseCatalog.Scenario.TenantMaintenanceRequest, example.Scenario);
        Assert.Contains("TEST", example.Title, StringComparison.Ordinal);
        Assert.Equal("Normal", example.Urgency);
        Assert.Equal("InAttesa", example.Status);
        Assert.False(example.Paid);
    }

    /// <summary>
    /// E07/F03/US02/T01 (NF-97): the demo stays gain the payments the collections report shows: cash, a bank transfer and cards, a card payment partly refunded
    /// and one that failed (never collected), a direct stay paid in part, and a stay of a channel with a balance still to collect whose check-out is past. Every
    /// amount is to the cent, a card payment carries the commission and the net the provider would report, and nothing outruns the price of its stay.
    /// </summary>
    [Fact]
    public void ReportCollections_TheDemoHasCashTransferAndCardPayments_APartlyPaidDirectStay_AndAChannelStayWithAnOverdueBalance_AllInvented()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.ReportCollections, DemoShowcaseCatalog.Scenarios);
        Assert.Equal("Payment", TestDataEntities.Payment);
        var houses = DemoShowcaseCatalog.Properties;
        var stays = houses.SelectMany(h => h.Bookings.Select(b => (House: h, Booking: b))).ToList();
        var ofTheScenario = stays.Where(s => s.Booking.Scenario == DemoShowcaseCatalog.Scenario.ReportCollections).ToList();
        Assert.NotEmpty(ofTheScenario);
        Assert.Equal(stays.Count, stays.Select(s => s.Booking.Key).Distinct(StringComparer.Ordinal).Count());
        Assert.All(ofTheScenario, s => Assert.EndsWith("@example.com", s.Booking.Email, StringComparison.Ordinal));

        // What a stay costs, as the showcase seeds it: the nights at the nightly rate and the cleaning, unless the host agreed a price.
        static decimal TotalOf(DemoPropertyTemplate house, DemoBookingTemplate booking) =>
            (booking.AgreedTotal ?? (house.NightlyRate * booking.Nights) + house.CleaningFee) + (booking.TouristTax ?? 0m);

        var payments = stays.SelectMany(s => (s.Booking.Payments ?? []).Select(p => (s.House, s.Booking, Payment: p))).ToList();
        Assert.NotEmpty(payments);
        foreach (var (_, booking, payment) in payments)
        {
            Assert.True(payment.Amount > 0m && payment.Amount == decimal.Round(payment.Amount, 2), $"{booking.Key}: an amount to the cent above zero");
            Assert.InRange(payment.RefundedAmount, 0m, payment.Amount);
            Assert.True(payment.DaysAgo >= 0, $"{booking.Key}: a payment cannot come in the future");
            Assert.True(
                (payment.RefundedAmount > 0m) == (payment.Status is PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded),
                $"{booking.Key}: a refund and the status that says so go together");
            if (payment.Card is { } card)
            {
                Assert.Equal(payment.Amount, card.Fee + card.Net);
                Assert.True(card.Fee > 0m && card.Net > 0m);
                Assert.True(payment.Status is PaymentStatus.Completed or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded, $"{booking.Key}: only a settled card payment has figures");
            }

            Assert.False(FiscalCopy.IsOtaBookingSource(booking.Source), $"{booking.Key}: a portal collects the money of its stays itself");
        }

        foreach (var group in payments.GroupBy(p => p.Booking.Key))
        {
            var (house, booking, _) = group.First();
            Assert.True(group.Sum(p => p.Payment.Amount) <= TotalOf(house, booking) + group.Sum(p => p.Payment.Status is PaymentStatus.Failed ? p.Payment.Amount : 0m), $"{booking.Key}: paid more than the stay costs");
        }

        var methods = payments.Select(p => p.Payment.Method).Distinct().ToList();
        Assert.Contains(PaymentMethod.CashOnArrival, methods);
        Assert.Contains(PaymentMethod.BankTransfer, methods);
        Assert.Contains(payments, p => p.Payment.Method == PaymentMethod.CreditCard && p.Payment.Card is not null && p.Payment.Status == PaymentStatus.Completed);
        Assert.Contains(payments, p => p.Payment.Status == PaymentStatus.PartiallyRefunded);
        Assert.Contains(payments, p => p.Payment.Status == PaymentStatus.Failed);

        var partial = Assert.Single(ofTheScenario, s => s.Booking.Source == BookingSource.Direct && s.Booking.Status == BookingStatus.Confirmed);
        var collected = (partial.Booking.Payments ?? []).Where(p => p.Status == PaymentStatus.Completed).Sum(p => p.Amount - p.RefundedAmount);
        Assert.InRange(collected, 0.01m, TotalOf(partial.House, partial.Booking) - 0.01m);
        Assert.True(partial.Booking.CheckInOffsetDays > 0);

        var channel = Assert.Single(ofTheScenario, s => s.Booking.Ota is { Balance: > 0m });
        var ota = channel.Booking.Ota!;
        Assert.True(OtaChannelActionPolicy.IsChannelBooking(channel.Booking.Source, ota.ReservationId));
        Assert.Contains("TEST", ota.ReservationId, StringComparison.Ordinal);
        Assert.False(ota.CompanyCollect);
        Assert.True(channel.Booking.CheckInOffsetDays + channel.Booking.Nights < 0, "The stay is over: the balance is overdue.");
        Assert.Equal(TotalOf(channel.House, channel.Booking), ota.Paid + ota.Balance);
    }

    [Fact]
    public void ReportChannelCosts_TheDemoHasTwoChannelsWithCommissionAndNet_OneDeductedOneInvoiced_AndADirectStayWithAStoredStripeFee_AllInvented()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.ReportChannelCosts, DemoShowcaseCatalog.Scenarios);
        var stays = DemoShowcaseCatalog.Properties
            .SelectMany(h => h.Bookings.Select(b => (House: h, Booking: b)))
            .Where(s => s.Booking.Scenario == DemoShowcaseCatalog.Scenario.ReportChannelCosts)
            .ToList();
        Assert.Equal(stays.Count, stays.Select(s => s.Booking.Key).Distinct(StringComparer.Ordinal).Count());
        Assert.All(stays, s => Assert.EndsWith("@example.com", s.Booking.Email, StringComparison.Ordinal));
        Assert.All(stays, s => Assert.Equal(BookingStatus.CheckedOut, s.Booking.Status));
        Assert.All(stays, s => Assert.True(s.Booking.CheckInOffsetDays + s.Booking.Nights < 0, $"{s.Booking.Key}: a finished stay"));

        var channels = stays.Where(s => s.Booking.Ota is not null).ToList();
        Assert.Equal(2, channels.Count);
        Assert.Equal(channels.Count, channels.Select(s => s.Booking.Ota!.ReservationId).Distinct(StringComparer.Ordinal).Count());
        foreach (var (_, booking) in channels)
        {
            var ota = booking.Ota!;
            Assert.Contains("TEST", ota.ReservationId, StringComparison.Ordinal);
            Assert.True(OtaChannelActionPolicy.IsChannelBooking(booking.Source, ota.ReservationId));
            Assert.True(ota.Commission > 0m && ota.Net > 0m && ota.Paid > 0m);
            Assert.Equal(ota.Paid - ota.Commission, ota.Net);
            Assert.InRange(ota.Commission!.Value / ota.Paid!.Value, 0.05m, 0.25m);
            Assert.Equal(0m, ota.Balance);
        }

        var deducted = Assert.Single(channels, s => s.Booking.Ota!.CommissionIncludedInPayments == true);
        Assert.True(deducted.Booking.Ota!.CompanyCollect);
        var invoiced = Assert.Single(channels, s => s.Booking.Ota!.CommissionIncludedInPayments == false);
        Assert.False(invoiced.Booking.Ota!.CompanyCollect);
        Assert.NotEqual(deducted.Booking.Source, invoiced.Booking.Source);

        var direct = Assert.Single(stays, s => s.Booking.Source == BookingSource.Direct);
        var payment = Assert.Single(direct.Booking.Payments!);
        Assert.Equal(PaymentMethod.CreditCard, payment.Method);
        var card = Assert.IsType<DemoPaymentProviderTemplate>(payment.Card);
        Assert.Equal(payment.Amount, card.Fee + card.Net);
        Assert.True(card.Fee > 0m && card.Fee < payment.Amount * 0.05m);
    }

    [Fact]
    public void BookingFourOrigins_TheDemoHasAStayForEachOrigin_WithAnAttributionTheRealRulesKeep_AllInvented()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.BookingFourOrigins, DemoShowcaseCatalog.Scenarios);
        var stays = DemoShowcaseCatalog.Properties
            .SelectMany(h => h.Bookings.Select(b => (House: h, Booking: b)))
            .Where(s => s.Booking.Scenario == DemoShowcaseCatalog.Scenario.BookingFourOrigins)
            .ToList();

        Assert.Equal(stays.Count, stays.Select(s => s.Booking.Key).Distinct(StringComparer.Ordinal).Count());
        Assert.Single(stays.Select(s => s.House.Key).Distinct(StringComparer.Ordinal));
        Assert.All(stays, s => Assert.EndsWith("@example.com", s.Booking.Email, StringComparison.Ordinal));
        Assert.All(stays, s => Assert.Equal(BookingStatus.Confirmed, s.Booking.Status));
        Assert.All(stays, s => Assert.True(s.Booking.CheckInOffsetDays > 0, $"{s.Booking.Key}: a stay ahead"));

        var origins = stays.Select(s => BookingOrigins.Of(s.Booking.Source, s.Booking.Attribution?.Source)).ToList();
        Assert.Equal(Enum.GetValues<BookingOrigin>().Order(), origins.Distinct().Order());
        Assert.Equal(2, origins.Count(o => o == BookingOrigin.AgencySite));
        Assert.Contains(stays, s => s.Booking.Attribution?.Source == BookingAttribution.AgencySiteSource);
        Assert.Contains(stays, s => s.Booking.Attribution?.Source == BookingAttribution.OctorateBookingEngineSource);

        Assert.All(stays.Where(s => s.Booking.Attribution is not null), s =>
        {
            var template = s.Booking.Attribution!;
            Assert.Equal(
                new BookingAttributionValues(template.Source, template.Medium, template.Campaign, template.ReferrerHost),
                BookingAttribution.Sanitize(new BookingAttributionInput(template.Source, template.Medium, template.Campaign, template.ReferrerHost)));
            Assert.True(template.ReferrerHost is null || template.ReferrerHost.EndsWith(".example.com", StringComparison.Ordinal));
        });

        Assert.All(stays.Where(s => s.Booking.Source != BookingSource.Direct), s => Assert.Null(s.Booking.Attribution));

        var reservations = stays.Where(s => s.Booking.Ota is not null).Select(s => s.Booking.Ota!.ReservationId).ToList();
        Assert.Equal(2, reservations.Count);
        Assert.All(reservations, id =>
        {
            Assert.Contains("TEST", id, StringComparison.Ordinal);
            Assert.InRange(id.Length, 1, Booking.OctorateReservationIdMaxLength);
        });
        var everyReservation = DemoShowcaseCatalog.Properties.SelectMany(h => h.Bookings).Where(b => b.Ota is not null).Select(b => b.Ota!.ReservationId).ToList();
        Assert.Equal(everyReservation.Count, everyReservation.Distinct(StringComparer.Ordinal).Count());

        Assert.All(
            stays.Where(s => s.Booking.Ota is not null && !OtaChannelActionPolicy.IsChannelBooking(s.Booking.Source, s.Booking.Ota.ReservationId)),
            s => Assert.Equal((null, null), (s.Booking.Ota!.CompanyCollect, s.Booking.Ota.CommissionIncludedInPayments)));
        Assert.All(
            stays.Where(s => s.Booking.Ota is not null),
            s => Assert.True(BookingOrigins.Of(s.Booking.Source, s.Booking.Attribution?.Source) is BookingOrigin.Portal or BookingOrigin.AgencySite));

        var house = Assert.Single(DemoShowcaseCatalog.Properties, h => h.Key == stays[0].House.Key);
        var taken = house.Bookings.Where(b => b.Status != BookingStatus.Cancelled).OrderBy(b => b.CheckInOffsetDays).ToList();
        for (var index = 1; index < taken.Count; index++)
        {
            Assert.True(
                taken[index - 1].CheckInOffsetDays + taken[index - 1].Nights <= taken[index].CheckInOffsetDays,
                $"{taken[index - 1].Key} and {taken[index].Key} overlap.");
        }
    }

    [Fact]
    public void ServiceWorkProof_EveryExampleMeetsTheRuleOfCompletion()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.ServiceWorkProof, DemoShowcaseCatalog.Scenarios);
        Assert.NotEmpty(DemoShowcaseCatalog.ServiceWorkProofExamples);
        Assert.All(DemoShowcaseCatalog.ServiceWorkProofExamples, example =>
        {
            Assert.Contains(DemoShowcaseCatalog.Properties, p => p.Key == example.PropertyKey);
            Assert.Contains("TEST", example.SupplierName, StringComparison.Ordinal);
            var template = Casazen.Core.ServiceRequests.WorkChecklist.TemplateFor(example.Category);
            Assert.NotEmpty(template);
            var hostPoints = Casazen.Core.ServiceRequests.WorkChecklist.NormalizeExtras(example.HostPoints);
            Assert.Equal(example.HostPoints ?? [], hostPoints);
            Assert.All(hostPoints, point => Assert.Contains("TEST", point, StringComparison.Ordinal));
            var items = Casazen.Core.Suppliers.ServiceRequestJson.ReadChecklist(
                Casazen.Core.ServiceRequests.WorkChecklist.FixedFor(example.Category, hostPoints)).Select(entry => entry.Id).ToList();
            Assert.All(example.OpenItems, item => Assert.Contains(item, items));
            Assert.True(example.AfterPhotos >= Casazen.Core.Suppliers.ServiceRequestCompletion.RequiredAfterPhotos(example.Category, hasChecklist: true), example.Key);
            Assert.True(example.BeforePhotos >= Casazen.Core.Suppliers.ServiceRequestCompletion.RequiredBeforePhotos(example.Category, hasChecklist: true), example.Key);
            if (example.OpenItems.Count > 0)
                Assert.True(example.Report?.Count(char.IsLetterOrDigit) >= 10, example.Key);
        });
        Assert.Contains(DemoShowcaseCatalog.ServiceWorkProofExamples, example => example.HostPoints is { Count: > 0 });
    }

    [Fact]
    public void ServiceRequestWithoutProperty_EveryExampleMeetsTheRuleOfThePlace()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.ServiceRequestWithoutProperty, DemoShowcaseCatalog.Scenarios);
        Assert.Contains(Casazen.Core.Features.FeatureFlags.ServiceRequestWithoutProperty, Casazen.Core.Features.FeatureFlags.All);
        Assert.NotEmpty(DemoShowcaseCatalog.ServiceRequestWithoutPropertyExamples);
        Assert.All(DemoShowcaseCatalog.ServiceRequestWithoutPropertyExamples, example =>
        {
            Assert.Equal(DemoShowcaseCatalog.Scenario.ServiceRequestWithoutProperty, example.Scenario);
            Assert.True(ServiceCategories.IsKnown(example.Category), example.Key);
            Assert.Contains("TEST", example.SupplierName, StringComparison.Ordinal);
            var location = Casazen.Core.ServiceRequests.ServiceRequestLocation.Normalize(example.Location);
            if (location is null)
                Assert.False(Casazen.Core.ServiceRequests.ServiceRequestLocation.IsRequiredWithoutProperty(example.Category), example.Key);
            else
            {
                Assert.StartsWith("TEST", location, StringComparison.Ordinal);
                Assert.InRange(location.Length, 1, Casazen.Core.ServiceRequests.ServiceRequestLocation.MaxLength);
            }
        });
        Assert.Contains(DemoShowcaseCatalog.ServiceRequestWithoutPropertyExamples, example => example.Marketplace);
        Assert.Contains(DemoShowcaseCatalog.ServiceRequestWithoutPropertyExamples, example => !example.Marketplace);
        Assert.Contains(DemoShowcaseCatalog.ServiceRequestWithoutPropertyExamples, example => example.Location is null);
    }

    [Fact]
    public void PropertyGeneralDetails_EveryExampleMeetsTheRulesOfTheSheet_AndNeverDerivesTheCin()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.PropertyGeneralDetails, DemoShowcaseCatalog.Scenarios);
        Assert.Contains(Casazen.Core.Features.FeatureFlags.PropertyGeneralDetails, Casazen.Core.Features.FeatureFlags.All);
        Assert.NotEmpty(DemoShowcaseCatalog.PropertyGeneralDetailsExamples);
        Assert.All(DemoShowcaseCatalog.PropertyGeneralDetailsExamples, example =>
        {
            Assert.Equal(DemoShowcaseCatalog.Scenario.PropertyGeneralDetails, example.Scenario);
            if (example.RegionalCode is { } code)
            {
                Assert.Contains("TEST", code, StringComparison.Ordinal);
                Assert.Equal(code, Casazen.Core.Properties.Services.PropertyGeneralDetails.NormalizeRegionalCode(code));
                Assert.NotEqual(CinStatus.Valid, CinFormat.GetStatus(code));
            }

            Casazen.Core.Properties.Services.PropertyGeneralDetails.EnsureOccupancy(example.StandardOccupancy, example.StandardOccupancy, example.MinimumOccupancy);
            Assert.Equal(example.LateArrivalSupplement is null, example.LateArrivalFee is null);
            if (example.LateArrivalSupplement is { } supplement)
                Assert.Contains("TEST", supplement, StringComparison.Ordinal);
        });
        Assert.Contains(DemoShowcaseCatalog.PropertyGeneralDetailsExamples, example => example.Action == DemoPropertySheetAction.Duplicated && example.RegionalCode is null);
        Assert.Contains(DemoShowcaseCatalog.PropertyGeneralDetailsExamples, example => example.Action == DemoPropertySheetAction.Archived);
    }

    [Fact]
    public void MarketplaceQuoteRequest_EveryExampleIsAQuestionToOneSupplier_WithoutAService()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.MarketplaceQuoteRequest, DemoShowcaseCatalog.Scenarios);
        Assert.Contains(Casazen.Core.Features.FeatureFlags.MarketplaceQuoteRequest, Casazen.Core.Features.FeatureFlags.All);
        Assert.NotEmpty(DemoShowcaseCatalog.MarketplaceQuoteRequestExamples);
        Assert.All(DemoShowcaseCatalog.MarketplaceQuoteRequestExamples, example =>
        {
            Assert.Equal(DemoShowcaseCatalog.Scenario.MarketplaceQuoteRequest, example.Scenario);
            Assert.True(ServiceCategories.IsKnown(example.Category), example.Key);
            Assert.Contains("TEST", example.SupplierName, StringComparison.Ordinal);
            Assert.StartsWith("TEST", example.Notes, StringComparison.Ordinal);
            if (example.QuoteCents is { } cents)
                Assert.True(ServiceRequestPricing.IsValidAmount(cents), example.Key);
        });
        Assert.Contains(DemoShowcaseCatalog.MarketplaceQuoteRequestExamples, example => example.QuoteCents is null);
        Assert.Contains(DemoShowcaseCatalog.MarketplaceQuoteRequestExamples, example => example.QuoteCents is not null);
    }

    [Fact]
    public void MarketplaceSupplierFacts_CoverFreeAndBusySuppliers_AndOneWithoutJobsYet()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.MarketplaceSupplierFacts, DemoShowcaseCatalog.Scenarios);
        Assert.All(DemoShowcaseCatalog.MarketplaceSupplierFactsExamples, example =>
        {
            Assert.Equal(DemoShowcaseCatalog.Scenario.MarketplaceSupplierFacts, example.Scenario);
            Assert.True(ServiceCategories.IsKnown(example.Category), example.SupplierName);
            Assert.Contains("TEST", example.SupplierName, StringComparison.Ordinal);
            Assert.InRange(example.HostRatings.Count, 0, example.CompletedJobs);
            Assert.All(example.HostRatings, rating =>
                Assert.InRange(rating, Casazen.Core.ServiceRequests.InterventionRatingRules.Min, Casazen.Core.ServiceRequests.InterventionRatingRules.Max));
        });
        Assert.Contains(Casazen.Core.Features.FeatureFlags.SupplierRatings, Casazen.Core.Features.FeatureFlags.All);
        Assert.Contains(DemoShowcaseCatalog.MarketplaceSupplierFactsExamples, example => example.HostRatings.Count > 0);
        Assert.Contains(DemoShowcaseCatalog.MarketplaceSupplierFactsExamples, example => example.HostRatings.Count == 0);
        Assert.Contains(DemoShowcaseCatalog.MarketplaceSupplierFactsExamples, example => example.FreeThisWeek);
        Assert.Contains(DemoShowcaseCatalog.MarketplaceSupplierFactsExamples, example => !example.FreeThisWeek);
        Assert.Contains(DemoShowcaseCatalog.MarketplaceSupplierFactsExamples, example => example.CompletedJobs == 0);
    }

    [Fact]
    public void ServiceRequestPhotos_EveryExampleBelongsToAQuoteRequest_AndStaysWithinTheLimits()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.ServiceRequestPhotos, DemoShowcaseCatalog.Scenarios);
        Assert.Contains(Casazen.Core.Features.FeatureFlags.ServiceRequestPhotos, Casazen.Core.Features.FeatureFlags.All);
        var requests = DemoShowcaseCatalog.MarketplaceQuoteRequestExamples.Select(example => example.Key).ToHashSet();
        Assert.All(DemoShowcaseCatalog.ServiceRequestPhotosExamples, example =>
        {
            Assert.Contains(example.RequestKey, requests);
            Assert.All(new[] { example.HostPhotos, example.SupplierPhotos }, side => Assert.True(side.Count <= RequestPhotos.MaxPerSide, example.Key));
            Assert.All(example.HostPhotos.Concat(example.SupplierPhotos), caption =>
            {
                Assert.StartsWith("TEST", caption, StringComparison.Ordinal);
                Assert.Equal(caption, RequestPhotos.NormalizeCaption(caption));
            });
        });
        Assert.Contains(DemoShowcaseCatalog.ServiceRequestPhotosExamples, example => example.HostPhotos.Count > 0 && example.SupplierPhotos.Count > 0);
        Assert.Contains(DemoShowcaseCatalog.ServiceRequestPhotosExamples, example => example.HostPhotos.Count == 0 && example.SupplierPhotos.Count == 0);
    }

    [Fact]
    public void PaymentReceivables_EveryExampleOwesSomething_AndTheCurrenciesStayApart()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.PaymentReceivables, DemoShowcaseCatalog.Scenarios);
        Assert.Contains(Casazen.Core.Features.FeatureFlags.PaymentReceivables, Casazen.Core.Features.FeatureFlags.All);
        Assert.NotEmpty(DemoShowcaseCatalog.PaymentReceivableExamples);
        Assert.All(DemoShowcaseCatalog.PaymentReceivableExamples, example =>
        {
            Assert.Equal(DemoShowcaseCatalog.Scenario.PaymentReceivables, example.Scenario);
            Assert.True(StayCurrency.IsSupported(example.Currency), example.Key);
            Assert.InRange(example.Paid, 0m, example.Total - 0.01m);
        });
        Assert.Equal(2, DemoShowcaseCatalog.PaymentReceivableExamples.Select(example => example.Currency).Distinct().Count());
        Assert.Contains(DemoShowcaseCatalog.PaymentReceivableExamples, example => example.ArrivalInDays < 0 && !example.ChannelCollects);
        Assert.Contains(DemoShowcaseCatalog.PaymentReceivableExamples, example => example.ChannelCollects);
    }

    [Fact]
    public void DirectBookingDeposit_EveryExampleFollowsTheRuleOfTheCheckout_AndBothMomentsOfTheBalanceAreThere()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.DirectBookingDeposit, DemoShowcaseCatalog.Scenarios);
        Assert.Contains(Casazen.Core.Features.FeatureFlags.DirectBookingDeposit, Casazen.Core.Features.FeatureFlags.All);
        Assert.All(DemoShowcaseCatalog.DirectBookingDepositExamples, example =>
        {
            Assert.Equal(Casazen.Core.Services.BookingDepositRules.AmountOf(example.Total, example.DepositPercent), example.Deposit);
            Assert.Equal(example.BalanceCharged, example.BalanceInDays < 0);
            Assert.EndsWith("@example.com", example.GuestEmail);
        });
        Assert.Contains(DemoShowcaseCatalog.DirectBookingDepositExamples, example => example.BalanceCharged);
        Assert.Contains(DemoShowcaseCatalog.DirectBookingDepositExamples, example => !example.BalanceCharged);
    }

    [Fact]
    public void OwnDomainSurfaces_TheExamplesShowTheBookingSiteOnAndOff_OnReservedDomains()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.OwnDomainSurfaces, DemoShowcaseCatalog.Scenarios);
        Assert.All(DemoShowcaseCatalog.OwnDomainSurfacesExamples, example => Assert.EndsWith(".example.com", example.Domain));
        Assert.Contains(DemoShowcaseCatalog.OwnDomainSurfacesExamples, example => example.BookingSite);
        Assert.Contains(DemoShowcaseCatalog.OwnDomainSurfacesExamples, example => !example.BookingSite);
    }

    [Fact]
    public void DashboardCleaningAssign_EveryDepartureOffersTestSuppliers_AndOneStillWaitsForACleaner()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.DashboardCleaningAssign, DemoShowcaseCatalog.Scenarios);
        Assert.Contains(Casazen.Core.Features.FeatureFlags.DashboardCleaningAssign, Casazen.Core.Features.FeatureFlags.All);
        Assert.NotEmpty(DemoShowcaseCatalog.DashboardCleaningAssignExamples);
        Assert.All(DemoShowcaseCatalog.DashboardCleaningAssignExamples, example =>
        {
            Assert.Equal(DemoShowcaseCatalog.Scenario.DashboardCleaningAssign, example.Scenario);
            Assert.InRange(example.DepartureInDays, 0, 7);
            Assert.NotEmpty(example.CandidateSupplierNames);
            Assert.All(example.CandidateSupplierNames, name => Assert.StartsWith("TEST", name, StringComparison.Ordinal));
            if (example.AssignedSupplierName is { } assigned)
                Assert.Contains(assigned, example.CandidateSupplierNames);
        });
        Assert.Contains(DemoShowcaseCatalog.DashboardCleaningAssignExamples, example => example.AssignedSupplierName is null);
    }

    [Fact]
    public void OwnerMonthlyStatement_OneOwnerAcrossItsHouses_TheCurrenciesStayApart_AndTheTransferIsAfterTheWithholding()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.OwnerMonthlyStatement, DemoShowcaseCatalog.Scenarios);
        Assert.Contains(Casazen.Core.Features.FeatureFlags.OwnerMonthlyStatement, Casazen.Core.Features.FeatureFlags.All);
        var examples = DemoShowcaseCatalog.OwnerMonthlyStatementExamples;
        Assert.NotEmpty(examples);
        Assert.Single(examples.Select(e => e.OwnerName).Distinct());
        Assert.True(examples.Select(e => e.PropertyKey).Distinct().Count() > 1, "one statement covers all the houses of the owner");
        Assert.True(examples.Select(e => e.Currency).Distinct().Count() > 1, "a second currency shows the totals are never added up");
        Assert.All(examples, e =>
        {
            Assert.Equal(DemoShowcaseCatalog.Scenario.OwnerMonthlyStatement, e.Scenario);
            Assert.StartsWith("TEST", e.OwnerName, StringComparison.Ordinal);
            Assert.True(StayCurrency.IsSupported(e.Currency), e.PropertyKey);
            Assert.Contains(DemoShowcaseCatalog.Properties, p => p.Key == e.PropertyKey);
            Assert.Equal(e.BookingsNet + e.Expenses - e.Withholding, e.Transferred);
            Assert.InRange(e.OwnStayNights, 0, 31);
        });

        var net = Assert.Single(DemoShowcaseCatalog.OwnerBookingNetExamples);
        var euro = Assert.Single(examples, e => e.PropertyKey == net.PropertyKey);
        Assert.Equal(net.Stay + net.ChannelCommission + net.AgencyCommission + net.Costs, euro.BookingsNet);
        var intervention = Assert.Single(DemoShowcaseCatalog.InterventionPayerExamples, i => i.Key == euro.InterventionKey);
        Assert.Equal(Casazen.Core.ServiceRequests.Enums.ServiceRequestPayer.Owner, intervention.Payer);
        Assert.Equal(-intervention.FinalAmountCents!.Value / 100m, euro.Expenses);
    }

    [Fact]
    public void DashboardPlanner_EveryTaskSitsOnTheDayOfItsStay_AndOneHouseTurnsOverToday()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.DashboardPlanner, DemoShowcaseCatalog.Scenarios);
        Assert.Contains(Casazen.Core.Features.FeatureFlags.DashboardPlanner, Casazen.Core.Features.FeatureFlags.All);
        var examples = DemoShowcaseCatalog.DashboardPlannerExamples;
        Assert.Equal(Enum.GetValues<DemoDashboardPlannerTask>().Order(), examples.Select(e => e.Task).Distinct().Order());
        Assert.All(examples, e =>
        {
            Assert.Equal(DemoShowcaseCatalog.Scenario.DashboardPlanner, e.Scenario);
            Assert.InRange(e.DayOffset, 0, 6);
            var house = Assert.Single(DemoShowcaseCatalog.Properties, p => p.Key == e.PropertyKey);
            if (e.Task == DemoDashboardPlannerTask.Intervention)
            {
                Assert.Null(e.BookingKey);
                var request = Assert.Single(DemoShowcaseCatalog.InterventionPayerExamples, i => i.Key == e.ServiceRequestKey);
                Assert.Equal(e.PropertyKey, request.PropertyKey);
                return;
            }

            Assert.Null(e.ServiceRequestKey);
            var stay = Assert.Single(house.Bookings, b => b.Key == e.BookingKey);
            Assert.NotEqual(BookingStatus.Cancelled, stay.Status);
            Assert.EndsWith("@example.com", stay.Email, StringComparison.Ordinal);
            var day = e.Task is DemoDashboardPlannerTask.CleaningToAssign or DemoDashboardPlannerTask.BalanceToCollect
                ? stay.CheckInOffsetDays + stay.Nights
                : stay.CheckInOffsetDays;
            Assert.Equal(e.DayOffset, day);
            if (e.Task == DemoDashboardPlannerTask.ApprovalPending)
            {
                Assert.Equal(BookingStatus.Pending, stay.Status);
            }
        });

        var departure = Assert.Single(examples, e => e.Task == DemoDashboardPlannerTask.CleaningToAssign);
        var arrival = Assert.Single(examples, e => e.Task == DemoDashboardPlannerTask.IdentityToVerify);
        Assert.Equal((departure.PropertyKey, 0), (arrival.PropertyKey, arrival.DayOffset));
        Assert.Equal(0, departure.DayOffset);
    }

    [Fact]
    public void DashboardGuestPanels_GiveBackWhatTheRuleOfTheTouristTaxSays()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.DashboardGuestPanels, DemoShowcaseCatalog.Scenarios);
        Assert.Equal(2, DemoShowcaseCatalog.TouristTaxRefundExamples.Select(e => e.Method).Distinct().Count());
        Assert.All(DemoShowcaseCatalog.TouristTaxRefundExamples, e =>
        {
            Assert.Contains("TEST", e.GuestName, StringComparison.Ordinal);
            var facts = new Casazen.Core.TouristTax.TouristTaxCollectionFacts(
                StayActive: true, EndedBeforeAnyNight: false, Casazen.Core.Entities.TouristTaxCollector.Host, AmountDue: e.Owed, ConfirmedAmountDue: e.Owed,
                IncludedInBooking: 0m, Casazen.Core.Entities.Enums.TouristTaxCollectionStatus.PaidOnline, e.CollectedOnline, RefundedOnline: 0m);
            Assert.Equal(e.Refund, Casazen.Core.TouristTax.TouristTaxCollectionRules.Evaluate(facts).RefundDue);
            Assert.Equal(0m, Casazen.Core.TouristTax.TouristTaxCollectionRules.Evaluate(facts with { ReturnedByHost = e.Refund }).RefundDue);
        });
    }

    [Fact]
    public void DashboardWorkPanels_FollowTheRulesOfTheCleaningAndOfTheOwnerInbox()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.DashboardWorkPanels, DemoShowcaseCatalog.Scenarios);
        Assert.NotEmpty(DemoShowcaseCatalog.CleaningMoveExamples);
        Assert.All(DemoShowcaseCatalog.CleaningMoveExamples, e => Assert.Equal(e.CanMove, Casazen.Core.Cleaning.BookingCleaningScheduleRules.CanMove(
            new Casazen.Core.Entities.ServiceRequest { Status = e.Status, StartedAt = e.Started ? DateTime.UtcNow : null })));
        Assert.NotEmpty(DemoShowcaseCatalog.OwnerQuestionExamples);
        Assert.All(DemoShowcaseCatalog.OwnerQuestionExamples, e =>
        {
            Assert.InRange(e.Subject.Length, 1, Casazen.Core.Entities.OwnerConversation.SubjectMaxLength);
            Assert.Contains("TEST", e.Subject, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void DashboardTodayCards_EveryInstructionBecomesStepsTheWizardAccepts()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.DashboardTodayCards, DemoShowcaseCatalog.Scenarios);
        Assert.Contains(Casazen.Core.Features.FeatureFlags.DashboardTodayCards, Casazen.Core.Features.FeatureFlags.All);
        Assert.NotEmpty(DemoShowcaseCatalog.RoutineInstructionExamples);
        Assert.All(DemoShowcaseCatalog.RoutineInstructionExamples, e =>
        {
            var answer = System.Text.Json.JsonSerializer.Serialize(new
            {
                @event = e.Event.ToString(),
                days = e.Days,
                action = e.Action.ToString(),
                minNights = e.MinNights,
                minGuests = e.MinGuests,
                directOnly = false,
            });
            Assert.Equal(
                new Casazen.Infrastructure.Routines.Services.RoutineDraft(e.Event, e.Days, e.Action, e.MinNights, e.MinGuests, false),
                Casazen.Infrastructure.Routines.Services.RoutineDraftPrompt.Parse(answer));
        });
    }

    [Fact]
    public void ComplianceWorkbench_TheDaysMakeAMonthFileTheOfficialRulesAccept()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.ComplianceWorkbench, DemoShowcaseCatalog.Scenarios);
        Assert.Contains(Casazen.Core.Features.FeatureFlags.ComplianceWorkbench, Casazen.Core.Features.FeatureFlags.All);
        Assert.Contains(DemoShowcaseCatalog.Ross1000Days, d => !d.Open);
        Assert.Contains(DemoShowcaseCatalog.Ross1000Days, d => d is { Open: true, OccupiedRooms: 0 });
        Assert.Contains(DemoShowcaseCatalog.Ross1000Days, d => d.OccupiedRooms > 0);
        Assert.All(DemoShowcaseCatalog.Ross1000Days, d =>
        {
            Assert.Equal(DemoShowcaseCatalog.Scenario.ComplianceWorkbench, d.Scenario);
            Casazen.Infrastructure.Ross1000.Ross1000MovementBuilder.Validate(new(d.Open, d.OccupiedRooms, d.AvailableRooms, d.AvailableBeds));
        });
    }

    [Fact]
    public void ComplianceEveningCheck_TheRulesSayOfEachReceiptWhatTheDemoSays()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.ComplianceEveningCheck, DemoShowcaseCatalog.Scenarios);
        var today = new DateOnly(2027, 1, 20);
        Assert.Contains(DemoShowcaseCatalog.ReceiptCheckExamples, e => e.Problem is null);
        Assert.All(DemoShowcaseCatalog.ReceiptCheckExamples, e =>
        {
            var arrival = today.AddDays(-e.ArrivedDaysAgo);
            var stay = new LedgerStay(Guid.NewGuid(), arrival, e.Guests, LedgerSend.Sent, arrival);
            var receipt = e.RecordsInReceipt is { } records
                ? new AlloggiatiReceiptReading(AlloggiatiReceiptState.Read, records)
                : e.HasReceipt ? AlloggiatiReceiptReading.Unreadable : default;

            var result = AlloggiatiLedger.Settle([stay], day => day == arrival ? receipt : default, today);

            Assert.Equal(e.Problem, result.Issues.SingleOrDefault()?.Code);
            Assert.Equal(e.Problem is null, result.Matched.ContainsKey(stay.Id));
        });
    }

    [Fact]
    public void IstatMonthRoutes_TheRulesSayOfEachHouseWhatTheDemoSays()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.IstatMonthRoutes, DemoShowcaseCatalog.Scenarios);
        var areas = Casazen.Infrastructure.Ross1000.Ross1000Areas.From(new ConfigurationBuilder().Build());
        Assert.All(DemoShowcaseCatalog.IstatMonthExamples, e =>
        {
            Assert.Equal(DemoShowcaseCatalog.Scenario.IstatMonthRoutes, e.Scenario);
            var place = Assert.Single(DemoShowcaseCatalog.Properties, p => p.Key == e.PropertyKey).Place;
            var status = areas.Find(place.IstatCode, ItalianRegions.FindByCode(place.RegionCode)?.IstatCode)?.Status;

            Assert.Equal(status == Casazen.Infrastructure.Ross1000.Ross1000AreaStatus.Verified, e.Route == Casazen.Core.Regulatory.Contracts.IstatRoute.Direct);
            Assert.Equal(e.DirectBlock == Casazen.Core.Regulatory.IstatBlockCodes.DirectToVerify, status == Casazen.Infrastructure.Ross1000.Ross1000AreaStatus.ToVerify);
            Assert.Equal(e.Route == Casazen.Core.Regulatory.Contracts.IstatRoute.Person, e.DirectBlock is not null && e.SiteBlock is not null);
            Assert.Equal(e.ReceiptIsRight, e.Receipt?.IsOf(e.Totals) ?? false);
        });
    }

    [Fact]
    public void RoutineProposals_EveryKindOfAnswerHasAnExampleTheAppReads()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.RoutineProposals, DemoShowcaseCatalog.Scenarios);
        Assert.Contains(Casazen.Core.Features.FeatureFlags.RoutineProposals, Casazen.Core.Features.FeatureFlags.All);
        Assert.Contains(DemoShowcaseCatalog.HostMessageTemplates, t => t.Body.Contains("{{guest_portal_link}}", StringComparison.Ordinal));
        var abilities = new Casazen.Infrastructure.Routines.Services.RoutineProposalAbilities(
            Enum.GetValues<RoutineActionType>().ToHashSet(), Casazen.Core.Services.MessageTemplateRenderer.Variables.ToHashSet(), Cases: true);
        var examples = DemoShowcaseCatalog.RoutineRequestExamples;
        Assert.Equal(
            Enum.GetValues<Casazen.Core.Routines.Models.RoutineProposalOutcome>().Where(o => o != Casazen.Core.Routines.Models.RoutineProposalOutcome.Unclear).Order(),
            examples.Select(e => e.Outcome).Distinct().Order());
        Assert.All(examples, e =>
        {
            var read = Casazen.Infrastructure.Routines.Services.RoutineProposalPrompt.Parse(e.Answer, abilities);
            Assert.Equal((e.Outcome, e.Reason), (read.Outcome, read.Reason));
        });
    }

    [Fact]
    public void ReportsSuite_TheStaysGiveEveryKindOfFigure()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.ReportsSuite, DemoShowcaseCatalog.Scenarios);
        Assert.Contains(Casazen.Core.Features.FeatureFlags.ReportsSuite, Casazen.Core.Features.FeatureFlags.All);
        static DateTime Midnight(DateOnly day) => day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var kept = DemoShowcaseCatalog.ReportStays.Where(s => s.CancelledOn is null)
            .Select(s => new Casazen.Core.Dashboard.Reports.ReportStay(
                Guid.NewGuid(), Guid.Empty, s.Source, s.Price, s.Price > 0m, Midnight(s.CheckIn), Midnight(s.CheckIn.AddDays(s.Nights)), Midnight(s.BookedOn), null))
            .ToList();

        var year = Casazen.Core.Dashboard.Reports.StayNights.FiguresOf(
            kept.Where(s => s.CheckIn.Year == 2026).ToList(), [], Midnight(new(2026, 1, 1)), Midnight(new(2027, 1, 1)));

        Assert.Equal((1200m, 133.33m, 1), (year.Revenue, year.Adr, year.UnpricedStays));
        Assert.Contains(DemoShowcaseCatalog.ReportStays, s => s.CancelledOn is not null);
        Assert.Contains(DemoShowcaseCatalog.ReportStays, s => s.CheckIn.Year == 2025);
        Assert.Equal(4, kept.Select(s => Casazen.Core.Dashboard.Reports.ReportStayRules.ChannelOf(s.Source)).Distinct().Count());
    }

    [Fact]
    public void HostAutomations_EveryKindHasSettingsTheRulesAccept_AndRequestsLeadWhereTheySay()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.HostAutomations, DemoShowcaseCatalog.Scenarios);
        Assert.Equal(
            Enum.GetValues<Casazen.Core.Routines.Enums.HostAutomationKind>().Order(),
            DemoShowcaseCatalog.HostAutomationExamples.Select(e => e.Kind).Order());
        Assert.All(DemoShowcaseCatalog.HostAutomationExamples, e =>
        {
            var settings = Casazen.Core.Routines.Services.HostAutomationRules.Default(Guid.NewGuid(), e.Kind);
            (settings.Mode, settings.DaysBefore) = (e.Mode, e.DaysBefore);
            Assert.True(Casazen.Core.Routines.Services.HostAutomationRules.IsValid(settings));
        });
        Assert.All(DemoShowcaseCatalog.BookingRequestExamples, e => Assert.Equal(e.Recommended, Casazen.Core.Routines.Services.BookingRequestDecision
            .Evaluate(e.Facts, Casazen.Core.Routines.Enums.BookingRequestCondition.AllChecks).Recommended));
    }

    [Fact]
    public void HostTaskAutomation_EveryExampleIsAStayCasaZenCanServeAlone()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.HostTaskAutomation, DemoShowcaseCatalog.Scenarios);
        Assert.Contains(Casazen.Core.Features.FeatureFlags.HostTaskAutomation, Casazen.Core.Features.FeatureFlags.All);
        var examples = DemoShowcaseCatalog.HostTaskAutomationExamples;
        Assert.Equal(Enum.GetValues<DemoAutomatedTask>().Order(), examples.Select(e => e.Task).Distinct().Order());
        Assert.All(examples, e =>
        {
            var house = Assert.Single(DemoShowcaseCatalog.Properties, p => p.Key == e.PropertyKey);
            var stay = Assert.Single(house.Bookings, b => b.Key == e.BookingKey);
            Assert.NotEqual(BookingStatus.Cancelled, stay.Status);
            if (e.Task == DemoAutomatedTask.UsualCleaning)
            {
                Assert.Contains(DemoShowcaseCatalog.CleaningSetups, setup => setup.PropertyKey == e.PropertyKey);
                Assert.InRange(stay.CheckInOffsetDays + stay.Nights, 0, 7);
            }
            else
            {
                Assert.True(stay.CheckInOffsetDays <= 0);
            }
        });
    }

    [Fact]
    public void ReportsMoney_TheYearSaysSomethingInEveryView()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.ReportsMoney, DemoShowcaseCatalog.Scenarios);
        var year = DemoShowcaseCatalog.ReportYear;
        var house = Guid.NewGuid();
        Assert.Contains(DemoShowcaseCatalog.Properties, p => p.Key == year.PropertyKey);
        Assert.All(year.Costs, c => Assert.Contains("TEST", c.Supplier, StringComparison.Ordinal));

        var facts = new Casazen.Core.Dashboard.Reports.ReportMarginFacts(
            [new(house, year.Revenue, 0m, year.ChannelCosts, false)],
            year.Costs.Select(c => new Casazen.Core.Dashboard.Reports.ReportMarginCost(
                Guid.NewGuid(), house, c.Day, c.Category, null, c.Supplier, c.Amount, "EUR")).ToList(),
            [new(house, year.OwnersNet, 0m)],
            null,
            "EUR");
        var total = Casazen.Core.Dashboard.Reports.ReportMarginRules.TotalOf(facts, 1, ownersHidden: false);
        Assert.Equal((290m, 120m, 1), (total.Amounts.ServiceCosts, total.Amounts.ToAgency, total.ExtraordinaryCount));

        var today = new DateOnly(2026, 12, 17);
        Assert.Equal(
            year.Balances.Select(b => b.DaysSinceDeparture),
            year.Balances.Select(b => Casazen.Core.Dashboard.Reports.ReportCollectionsRules.DaysOverdue(today.AddDays(-b.DaysSinceDeparture), today)));
        Assert.Contains(Casazen.Core.Dashboard.Reports.ReportGuestRules.OriginsOf(year.GuestsByCountry), o => o.CountryCode is null);
    }

    [Fact]
    public void PropertyStartingValues_TheExampleIsValidForTheRulesOfTheHouses()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.PropertyStartingValues, DemoShowcaseCatalog.Scenarios);
        var example = DemoShowcaseCatalog.PropertyStartingValuesExample;

        Casazen.Core.Properties.Services.PropertyStartingValueRules.EnsurePricing(example.Pricing);
        Casazen.Core.Properties.Services.PropertyGeneralDetails.EnsureLateArrival(example.Sheet.CheckInFrom, example.Sheet.LateArrivalUntil);
        Assert.NotNull(Casazen.Core.Properties.Services.PropertyBulkField.Of(example.BulkField).Normalize(example.BulkValue));
        Assert.All(example.BulkPropertyKeys, key => Assert.Single(DemoShowcaseCatalog.Properties, p => p.Key == key));
    }

    [Fact]
    public void RevenueStrategy_TheExampleIsValidAndSpeaksOfDemoHouses()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.RevenueStrategy, DemoShowcaseCatalog.Scenarios);
        var example = DemoShowcaseCatalog.RevenueStrategyExample;
        var shortRent = DemoShowcaseCatalog.Properties.Where(p => p.Mode == RentalMode.Short).ToDictionary(p => p.Key);

        Casazen.Core.Pricing.Services.RevenueStrategyRules.EnsureValues(example.Values);
        Assert.All(example.Limits, limit =>
        {
            Assert.Contains(limit.PropertyKey, shortRent.Keys);
            Casazen.Core.Pricing.Services.RevenueStrategyRules.Normalize(new Casazen.Core.Pricing.Contracts.RevenueHouseLimit(Guid.NewGuid(), limit.PriceFloor, limit.PriceCeiling));
        });
        Assert.Contains(example.Limits, limit => shortRent[limit.PropertyKey].NightlyRate < limit.PriceFloor);

        Assert.Equal(3, example.Periods.Count);
        Assert.All(example.Periods, period =>
        {
            Assert.Contains("TEST", period.Name, StringComparison.Ordinal);
            Assert.All(period.PropertyKeys ?? [], key => Assert.Contains(key, shortRent.Keys));
            var (from, to) = period.NextFrom(new DateOnly(2026, 12, 27));
            Casazen.Core.Pricing.Services.RevenueStrategyRules.Normalize(
                new Casazen.Core.Pricing.Contracts.RevenuePeriodInput(period.Name, from, to, period.Demand, null));
        });
    }

    [Theory]
    [InlineData("2027-06-19", 2027)]
    [InlineData("2027-06-24", 2027)]
    [InlineData("2027-06-25", 2028)]
    public void RevenuePeriod_IsTheNextOneNotYetOver(string today, int year)
    {
        var fair = DemoShowcaseCatalog.RevenueStrategyExample.Periods[0];

        Assert.Equal((new DateOnly(year, 6, 20), new DateOnly(year, 6, 24)), fair.NextFrom(DateOnly.Parse(today, System.Globalization.CultureInfo.InvariantCulture)));
    }

    [Fact]
    public void BookingLabels_EveryExampleIsAValidLabelOnADemoStay()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.BookingLabels, DemoShowcaseCatalog.Scenarios);
        Assert.NotEmpty(DemoShowcaseCatalog.BookingLabelExamples);
        Assert.All(DemoShowcaseCatalog.BookingLabelExamples, example =>
        {
            Assert.Contains("TEST", example.Name, StringComparison.Ordinal);
            Assert.InRange(example.Name.Length, 1, Casazen.Core.Bookings.Entities.BookingLabel.NameMaxLength);
            Assert.True(Casazen.Core.Properties.Services.PropertyPlannerIdentity.IsValidColor(example.Color));
            var house = Assert.Single(DemoShowcaseCatalog.Properties, p => p.Key == example.PropertyKey);
            Assert.Single(house.Bookings, b => b.Key == example.BookingKey);
        });
    }

    [Fact]
    public void OwnerPortalVisibility_TheExampleHidesOneSectionAndKeepsTheOthers()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.OwnerPortalVisibility, DemoShowcaseCatalog.Scenarios);
        var settings = DemoShowcaseCatalog.OwnerPortalVisibilityExample.Settings;

        Assert.False(settings.AllowMessages);
        Assert.True(settings.ShowBookings && settings.ShowStatements && settings.ShowDocuments);
        Assert.Contains(settings.DefaultLanguage, new[] { "it", "en" });
    }

    [Fact]
    public void GuestListGroupFilter_EveryGroupIsATestGroupOfTestGuests()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.GuestListGroupFilter, DemoShowcaseCatalog.Scenarios);
        Assert.NotEmpty(DemoShowcaseCatalog.GuestGroupFilterExamples);
        Assert.All(DemoShowcaseCatalog.GuestGroupFilterExamples, example =>
        {
            Assert.Equal(DemoShowcaseCatalog.Scenario.GuestListGroupFilter, example.Scenario);
            Assert.Contains("TEST", example.GroupName, StringComparison.Ordinal);
            Assert.NotEmpty(example.GuestEmails);
            Assert.All(example.GuestEmails, email => Assert.EndsWith("@example.com", email, StringComparison.Ordinal));
        });
    }

    [Fact]
    public void AgencyLateArrival_TheAgencyTimeIsInheritedOnlyWithoutAnOwnOne()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.AgencyLateArrival, DemoShowcaseCatalog.Scenarios);
        Assert.NotEmpty(DemoShowcaseCatalog.AgencyLateArrivalExamples);
        Assert.All(DemoShowcaseCatalog.AgencyLateArrivalExamples, example =>
        {
            Assert.Equal(DemoShowcaseCatalog.Scenario.AgencyLateArrival, example.Scenario);
            Casazen.Core.Properties.Services.PropertyGeneralDetails.EnsureLateArrival(example.CheckInTo, example.OwnLateArrivalUntil);
            var effective = Casazen.Core.Properties.Services.PropertyGeneralDetails.EffectiveLateArrival(
                example.OwnLateArrivalUntil, example.AgencyLateArrivalUntil, example.CheckInTo);
            Assert.Equal(example.OwnLateArrivalUntil ?? example.AgencyLateArrivalUntil, effective.Value);
        });
        Assert.Contains(DemoShowcaseCatalog.AgencyLateArrivalExamples, example => example.OwnLateArrivalUntil is null);
        Assert.Contains(DemoShowcaseCatalog.AgencyLateArrivalExamples, example => example.OwnLateArrivalUntil is not null);
    }

    [Fact]
    public void InterventionPayer_EveryExampleMeetsThePayerRules_AndTheReassignedOneNamesAnotherSupplier()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.InterventionPayer, DemoShowcaseCatalog.Scenarios);
        Assert.Contains(Casazen.Core.Features.FeatureFlags.InterventionPayer, Casazen.Core.Features.FeatureFlags.All);
        Assert.NotEmpty(DemoShowcaseCatalog.InterventionPayerExamples);
        var ownedProperties = DemoShowcaseCatalog.PropertyOwnerships.Select(o => o.PropertyKey).ToHashSet(StringComparer.Ordinal);
        Assert.All(DemoShowcaseCatalog.InterventionPayerExamples, example =>
        {
            Assert.Equal(DemoShowcaseCatalog.Scenario.InterventionPayer, example.Scenario);
            Assert.True(ServiceCategories.IsKnown(example.Category), example.Key);
            Assert.Contains("TEST", example.SupplierName, StringComparison.Ordinal);
            Assert.StartsWith("TEST", example.Notes, StringComparison.Ordinal);
            Assert.Null(Casazen.Core.ServiceRequests.InterventionPayerRules.RefusalOf(
                example.Payer, ownedProperties.Contains(example.PropertyKey)));
            if (example.PreviousSupplierName is { } previous)
            {
                Assert.Contains("TEST", previous, StringComparison.Ordinal);
                Assert.NotEqual(example.SupplierName, previous);
            }
        });
        foreach (var payer in Enum.GetValues<Casazen.Core.ServiceRequests.Enums.ServiceRequestPayer>())
            Assert.Contains(DemoShowcaseCatalog.InterventionPayerExamples, example => example.Payer == payer);
        Assert.Contains(DemoShowcaseCatalog.InterventionPayerExamples, example => example.PreviousSupplierName is not null);
        Assert.Contains(DemoShowcaseCatalog.InterventionPayerExamples, example =>
            example.Payer == Casazen.Core.ServiceRequests.Enums.ServiceRequestPayer.Owner && example.FinalAmountCents is > 0
            && example.Category != ServiceCategories.Cleaning);
        Assert.All(DemoShowcaseCatalog.InterventionPayerExamples.Where(e => e.FinalAmountCents is not null), e => Assert.True(e.FinalAmountCents > 0, e.Key));
    }

    [Fact]
    public void MarketplaceServicePrepaidBooking_EveryExampleCarriesTheGuaranteeOnTopOfAFixedPrice()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.MarketplaceServicePrepaidBooking, DemoShowcaseCatalog.Scenarios);
        Assert.NotEmpty(DemoShowcaseCatalog.PrepaidServiceBookingExamples);
        Assert.All(DemoShowcaseCatalog.PrepaidServiceBookingExamples, example =>
        {
            Assert.Equal(DemoShowcaseCatalog.Scenario.MarketplaceServicePrepaidBooking, example.Scenario);
            Assert.True(ServiceCategories.IsKnown(example.Category), example.Key);
            Assert.StartsWith("TEST", example.SupplierName, StringComparison.Ordinal);
            Assert.StartsWith("TEST", example.ServiceName, StringComparison.Ordinal);
            Assert.True(example.SupplierPrice > 0m, example.Key);
            var priceCents = (int)(example.SupplierPrice * 100m);
            Assert.Equal(Casazen.Core.Suppliers.SupplierCommission.SurchargeCents(priceCents, 10m) / 100m, example.Guarantee);
            if (example.PropertyKey is { } propertyKey)
            {
                Assert.Contains(DemoShowcaseCatalog.Properties, p => p.Key == propertyKey);
                Assert.Null(example.Location);
            }
            else
            {
                var location = Casazen.Core.ServiceRequests.ServiceRequestLocation.Normalize(example.Location);
                Assert.True(location is not null || !Casazen.Core.ServiceRequests.ServiceRequestLocation.IsRequiredWithoutProperty(example.Category), example.Key);
                Assert.StartsWith("TEST", location ?? "TEST", StringComparison.Ordinal);
            }
        });
        Assert.Contains(DemoShowcaseCatalog.PrepaidServiceBookingExamples, example => example.PropertyKey is null);
        Assert.Contains(DemoShowcaseCatalog.PrepaidServiceBookingExamples, example => example.PropertyKey is not null);
    }

    [Fact]
    public void ServiceDisputeEvidence_EveryExampleIsAValidDisputeOfAProvedJob()
    {
        Assert.Contains(DemoShowcaseCatalog.Scenario.ServiceDisputeEvidence, DemoShowcaseCatalog.Scenarios);
        var policy = new Casazen.Core.SupplierPayments.ServiceDisputeAiPolicy(AutoDecide: true, ThresholdPercent: 90, MaxAutoRefundCents: 3_000);
        var opened = new DateTime(2026, 12, 17, 8, 0, 0, DateTimeKind.Utc);
        Assert.All(DemoShowcaseCatalog.ServiceDisputeExamples, example =>
        {
            Assert.Contains(DemoShowcaseCatalog.ServiceWorkProofExamples, proof => proof.Key == example.WorkProofKey);
            Assert.InRange(example.PayerPhotos, 0, Casazen.Core.SupplierPayments.ServiceDisputeEvidence.MaxPhotosPerSide);
            Assert.InRange(example.SupplierPhotos, 0, Casazen.Core.SupplierPayments.ServiceDisputeEvidence.MaxPhotosPerSide);
            Assert.NotEmpty(example.AiReasons);
            Assert.All(example.AiReasons, reason => Assert.StartsWith("TEST", reason, StringComparison.Ordinal));
            Assert.Equal(example.AiReasons, Casazen.Core.SupplierPayments.ServiceDisputeAiRules.CleanReasons(example.AiReasons));
            Assert.NotNull(example.AiReasonsEn);
            Assert.Equal(example.AiReasons.Count, example.AiReasonsEn.Count);
            Assert.All(example.AiReasonsEn, reason => Assert.StartsWith("TEST", reason, StringComparison.Ordinal));
            if (example.RedoAnswer != Casazen.Core.SupplierPayments.Enums.ServiceDisputeRedoAnswer.None)
                Assert.Equal(Casazen.Core.SupplierPayments.Enums.ServiceDisputeSupplierOffer.Redo, example.Offer);

            var assessment = new Casazen.Core.SupplierPayments.ServiceDisputeAiAssessment(example.AiOutcome, example.AiRefundCents, example.AiConfidence, example.AiReasons);
            var facts = new Casazen.Core.SupplierPayments.ServiceDisputeAiFacts(example.Reason, NoShow: false, SupplierReplied: true, RefundableCents: 6_000, opened);
            var hold = Casazen.Core.SupplierPayments.ServiceDisputeAiRules.Hold(policy, assessment, facts, TimeSpan.FromHours(24), opened.AddHours(7));
            var expected = example.Path == DemoServiceDisputeAiPath.StaffDecides
                ? Casazen.Core.SupplierPayments.Enums.ServiceDisputeAiHold.BelowThreshold
                : Casazen.Core.SupplierPayments.Enums.ServiceDisputeAiHold.None;
            Assert.Equal(expected, hold);
        });
        Assert.Equal(
            Enum.GetValues<DemoServiceDisputeAiPath>().Order(),
            DemoShowcaseCatalog.ServiceDisputeExamples.Select(example => example.Path).Distinct().Order());
        Assert.Contains(DemoShowcaseCatalog.ServiceDisputeExamples, example => example.PrivateCustomer);
        Assert.Contains(DemoShowcaseCatalog.ServiceDisputeExamples, example => example.RedoAnswer == Casazen.Core.SupplierPayments.Enums.ServiceDisputeRedoAnswer.Accepted);
        Assert.Contains(DemoShowcaseCatalog.ServiceDisputeExamples, example => example.RedoAnswer == Casazen.Core.SupplierPayments.Enums.ServiceDisputeRedoAnswer.Declined);
    }

    [Fact]
    public void GuestListInsights_AReturningGuestArrivingWithinTheWeek()
    {
        var stays = DemoShowcaseCatalog.Properties
            .SelectMany(p => p.Bookings)
            .Where(b => b.Scenario == DemoShowcaseCatalog.Scenario.GuestListInsights)
            .ToList();

        Assert.Equal(2, stays.Count);
        Assert.Single(stays.Select(b => b.Email).Distinct(StringComparer.OrdinalIgnoreCase));
        Assert.All(stays, b => Assert.EndsWith("@example.com", b.Email, StringComparison.Ordinal));
        Assert.All(stays, b => Assert.NotEqual(BookingStatus.Cancelled, b.Status));
        Assert.Contains(stays, b => b.CheckInOffsetDays + b.Nights <= 0);
        Assert.Contains(stays, b => b.CheckInOffsetDays > 0 && b.CheckInOffsetDays < Casazen.Core.Guests.Contracts.GuestListRules.ArrivingSoonDays);
    }
}
