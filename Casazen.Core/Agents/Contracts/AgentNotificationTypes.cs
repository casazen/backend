namespace Casazen.Core.Agents.Contracts;

/// <summary>The types of the bell written by the flows: the app writes the sentence, in the language of who reads.</summary>
public static class AgentNotificationTypes
{
    /// <summary>The entity is the run.</summary>
    public const string Question = "agent-question";

    /// <summary>The entity is the run.</summary>
    public const string HandedOver = "agent-handed-over";

    /// <summary>The entity is the flow.</summary>
    public const string OwnerChanged = "agent-flow-owner-changed";

    /// <summary>The entity is the flow a better version is ready for.</summary>
    public const string Improvement = "agent-improvement";

    /// <summary>For the platform staff. The entity is the alert.</summary>
    public const string StaffAlert = "staff-agents-alert";

    /// <summary>Somebody asks the owner of a flow to change it. The entity is the request, which the owner opens and goes on with.</summary>
    public const string ChangeRequested = "agent-change-requested";
}
