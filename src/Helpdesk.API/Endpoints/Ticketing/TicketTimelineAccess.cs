using Helpdesk.Shared.DTOs.Worklog;
using Helpdesk.Shared.Enums;
using Helpdesk.Shared.Models;

namespace Helpdesk.API.Endpoints.Ticketing;

internal static class TicketTimelineAccess
{
    private static readonly TimelineEventType[] WorkforceEvents =
        [TimelineEventType.Worklog, TimelineEventType.InternalNote, TimelineEventType.CustomerReply,
            TimelineEventType.TechnicianReply, TimelineEventType.SupportGroupAssignment];

    private static readonly TimelineEventType[] StaffEvents =
        [TimelineEventType.InternalNote, TimelineEventType.AssignmentChange, TimelineEventType.SupportGroupAssignment,
            TimelineEventType.SupportGroupAssignmentEmail, TimelineEventType.TechnicianAssignment];

    public static IQueryable<TicketTimelineEvent> Filter(
        IQueryable<TicketTimelineEvent> events, bool staff, bool restricted)
    {
        events = events.Where(item => item.EventType != TimelineEventType.EmailDelivery || item.QueueTransitionId == null);
        if (!staff) events = events.Where(item => !StaffEvents.Contains(item.EventType));
        if (restricted) events = events.Where(item => WorkforceEvents.Contains(item.EventType));
        return events;
    }

    public static bool Includes(TicketTimelineEventDto item, bool staff, bool restricted) =>
        (item.EventType != TimelineEventType.EmailDelivery || item.QueueTransitionId is null) &&
        (staff || !StaffEvents.Contains(item.EventType)) && (!restricted || WorkforceEvents.Contains(item.EventType));

    public static TicketTimelineEventDto Project(TicketTimelineEventDto item, bool restricted) => restricted
        ? new TicketTimelineEventDto
        {
            Id = item.Id,
            TicketId = item.TicketId,
            CreatedUtc = item.CreatedUtc,
            CreatedByUserId = item.EventType == TimelineEventType.SupportGroupAssignment ? string.Empty : item.CreatedByUserId,
            CreatedByUserName = item.EventType == TimelineEventType.SupportGroupAssignment ? string.Empty : item.CreatedByUserName,
            EventType = item.EventType,
            MessageText = item.EventType == TimelineEventType.SupportGroupAssignment ? "Support group assignment changed." : item.MessageText,
            Hours = item.Hours,
            RecordedHours = item.RecordedHours,
            WorkLogId = item.WorkLogId,
            TechnicianName = item.TechnicianName
        }
        : item;
}
