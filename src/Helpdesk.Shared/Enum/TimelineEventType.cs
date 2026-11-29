namespace Helpdesk.Shared.Enums;

public enum TimelineEventType
{
    Worklog = 0,
    EmailDelivery = 1,
    StatusChange = 2,
    AssignmentChange = 3,
    CustomerReply = 4,
    TechnicianReply = 5,
    SystemNotification = 6,
    InternalNote = 7,
    SupportGroupAssignment = 8,
    SupportGroupAssignmentEmail = 9,
    TechnicianAssignment = 10
}
