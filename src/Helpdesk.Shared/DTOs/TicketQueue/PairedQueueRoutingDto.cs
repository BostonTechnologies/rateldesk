namespace Helpdesk.Shared.DTOs.TicketQueue;

public sealed record PairedQueueApproval(string Id, string? Name, bool Eligible);
public sealed record PairedQueueCandidate(string Id, string Name);

public sealed record PairedQueueRoutingDto(long Revision, PairedQueueApproval[] Approved,
    PairedQueueCandidate[] Candidates, bool HasMore);

public sealed record SavePairedQueueRoutingRequest(long ExpectedRevision, string[] SupportGroupIds);
