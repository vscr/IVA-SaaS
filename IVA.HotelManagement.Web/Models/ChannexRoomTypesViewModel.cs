namespace IVA.HotelManagement.Web.Models;

public sealed class ChannexRoomTypesViewModel
{
    public bool Configured { get; set; }
    public bool Initialized { get; set; }
    public string? Message { get; set; }
    public string? Error { get; set; }
    /// <summary>The remote state was read; when false no row carries a remote verdict and counts are not shown as 0.</summary>
    public bool RemoteChecked { get; set; }
    /// <summary>Another Channex operation held the hotel's lock, so the remote read was skipped. Not an error:
    /// the mappings are unchanged and the next page load reads again.</summary>
    public bool RemoteCheckBusy { get; set; }
    public List<RoomTypeRow> Types { get; set; } = new();
    /// <summary>Active rooms available to add to a type (not yet a member of another active type).</summary>
    public List<RoomOption> AssignableRooms { get; set; } = new();

    public sealed class RoomTypeRow
    {
        public int Id { get; set; }
        public string Code { get; set; } = "";
        public string Title { get; set; } = "";
        public bool Synced { get; set; }              // has a Channex room_type UUID
        public bool RemoteStatusKnown { get; set; }
        public string? RepairKind { get; set; }       // "room" | "rate" when a stored remote ID is missing
        public bool RemoteMismatch { get; set; }
        public bool LegacyMigrationPending { get; set; }
        public bool CanDelete { get; set; }
        public int MemberCount { get; set; }
        public bool Homogeneous { get; set; } = true; // all members share capacity/occupancy/price
        public List<MemberRow> Members { get; set; } = new();
        public List<RestrictionRow> Restrictions { get; set; } = new();
        // Controlled manual resolution for an ambiguous (pending) create.
        public bool NeedsRoomBinding { get; set; }
        public bool NeedsRateBinding { get; set; }
        public List<CandidateRow> ReconcileCandidates { get; set; } = new();
        /// <summary>Channex'teki fiyat planları: Standart ve OTA'da satılan IVA planları (uzak kimlikleriyle).</summary>
        public List<PlanRow> Plans { get; set; } = new();
    }

    public sealed class PlanRow
    {
        public string Name { get; set; } = "";
        public string? Title { get; set; }
        public string? ExternalRatePlanId { get; set; }
        public string? MealType { get; set; }
        public string Status { get; set; } = "";
        public string Badge { get; set; } = "text-bg-secondary";
        public bool Standard { get; set; }
    }

    public sealed class CandidateRow
    {
        public string RemoteId { get; set; } = "";
        public string Kind { get; set; } = "";      // "room" | "rate"
        public string Summary { get; set; } = "";
    }

    public sealed class RestrictionRow
    {
        public int Id { get; set; }
        public DateOnly StartDate { get; set; }
        public DateOnly EndDate { get; set; }
        public int MinStayArrival { get; set; }
        public bool ClosedToArrival { get; set; }
        public bool ClosedToDeparture { get; set; }
    }

    public sealed class MemberRow
    {
        public int MemberId { get; set; }
        public int RoomId { get; set; }
        public string RoomCode { get; set; } = "";
        public string RoomName { get; set; } = "";
        public int Capacity { get; set; }
        public int BaseGuestCount { get; set; }
        public decimal BasePrice { get; set; }
    }

    public sealed class RoomOption
    {
        public int RoomId { get; set; }
        public string Label { get; set; } = "";
    }
}
