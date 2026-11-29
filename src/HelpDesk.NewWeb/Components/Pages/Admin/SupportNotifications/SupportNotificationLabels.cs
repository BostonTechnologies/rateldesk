using Helpdesk.Shared.Enums;

namespace HelpDesk.NewWeb.Components.Pages.Admin.SupportNotifications;

internal static class SupportNotificationLabels
{
    public static string Reason(string code) => code switch
    {
        "SelectGroupAndModule" => "Select a destination group and ticket module.",
        "MissingRule" => "Enable assignment email on the group or configure an assignment email rule for this route.",
        "RuleDisabled" => "The route's email rule is disabled.",
        "GroupDisabled" => "The support group is disabled.",
        "GroupNotificationsDisabled" => "Assignment email is disabled in the support group's settings.",
        "DestinationUnavailable" => "The destination group is unavailable.",
        "InvalidCoverage" => "Check the active customer-provider relationship and enabled coverage for this group.",
        "ConfigurationChanged" => "The email rule or group settings changed after this assignment.",
        "CancelledByOperator" => "An operator cancelled future delivery.",
        "RemovedByOperator" => "An operator removed this email from the queue.",
        "MainQueue" => "Main Queue has no destination group.",
        "NoEligibleRecipients" => "No group members are eligible for email on this ticket module.",
        "MembershipDisabled" => "Group membership is disabled.",
        "AccountUnavailable" => "Check that the member has an active, resolved sign-in account.",
        "MissingTicketReadPermission" => "The member needs ticket read permission for this group and module.",
        "EmailOptedOut" => "The member opted out of support group assignment email.",
        "InvalidEmail" => "The member needs a valid email address.",
        "DuplicateEmail" => "Another eligible group member uses this email address.",
        "MissingAssignmentTemplate" => "The group assignment email template is missing.",
        "AssignmentEmailQueueFailed" => "Rendering or queuing this email failed. Check the template and Web URL.",
        "NoEffectiveMailbox" => "Configure a sender mailbox for this organization.",
        "MailboxDisabled" => "The sender mailbox is disabled.",
        "OutgoingDisabled" => "Outgoing mail is disabled for the sender.",
        "OutgoingNotConfigured" => "Configure outgoing mail for the sender mailbox.",
        "SmtpCredentialMissing" or "GraphCredentialMissing" => "Configure the sender's outgoing credential.",
        "GraphAuthenticationFailed" => "Check the Graph credential configured for the sender mailbox.",
        "GraphSendPermissionDenied" => "Check the Graph sending grant for the sender mailbox.",
        "TicketRecipientScopeChanged" => "The assignment or the recipient's current access changed.",
        "Suppressed" => "Email suppressed by mailbox loop protection.",
        "HistoricalGroupAssignment" => "This email belongs to a historical assignment.",
        "DispatchOutcomeUnknown" or "SubmissionOutcomeUnknown" => "Verify the result with the provider before retrying.",
        _ => code
    };

    public static string Event(SupportNotificationEventType value) => value switch
    {
        SupportNotificationEventType.TicketCreatedUnassigned => "New unassigned ticket",
        SupportNotificationEventType.TicketAssigned => "Ticket assigned",
        SupportNotificationEventType.TicketAssignedToSupportGroup => "Ticket assigned to support group",
        _ => value.ToString()
    };

    public static string RecipientType(SupportNotificationRecipientType value) => value switch
    {
        SupportNotificationRecipientType.SupportGroup => "Support group",
        SupportNotificationRecipientType.User => "User",
        _ => value.ToString()
    };

    public static string Channel(SupportNotificationChannel value) => value switch
    {
        SupportNotificationChannel.Email => "Email",
        _ => value.ToString()
    };

    public static string CoverageRole(SupportCoverageRole value) => value switch
    {
        SupportCoverageRole.Primary => "Primary",
        SupportCoverageRole.Escalation => "Escalation",
        SupportCoverageRole.Backup => "Backup",
        _ => value.ToString()
    };

    public static string MemberRole(SupportGroupMemberRole value) => value switch
    {
        SupportGroupMemberRole.Member => "Member",
        SupportGroupMemberRole.Lead => "Lead",
        SupportGroupMemberRole.Manager => "Manager",
        _ => value.ToString()
    };

    public static string MemberSource(SupportGroupMemberSource value) => value switch
    {
        SupportGroupMemberSource.Manual => "Manual",
        SupportGroupMemberSource.Bootstrap => "Bootstrap",
        SupportGroupMemberSource.External => "External",
        _ => value.ToString()
    };
}
