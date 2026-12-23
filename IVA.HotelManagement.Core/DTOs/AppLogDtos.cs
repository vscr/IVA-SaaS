namespace IVA.HotelManagement.Core.DTOs;

public class AppLogFilterDto
{
    /// <summary>Information, Warning, Error, Fatal, Debug, Verbose</summary>
    public string? Level { get; set; }

    /// <summary>Message ve Exception içinde arar</summary>
    public string? Search { get; set; }

    public string? ConversationId { get; set; }

    public DateTime? DateFrom { get; set; }

    public DateTime? DateTo { get; set; }

    public int Page { get; set; } = 1;

    public int PageSize { get; set; } = 50;
}

public class AppLogListDto
{
    public int Id { get; set; }
    public DateTime TimeStamp { get; set; }
    public string Level { get; set; } = string.Empty;
    public string? Message { get; set; }
    public string? MessageTemplate { get; set; }
    public string? Exception { get; set; }
    public string? Properties { get; set; }
    public string? ConversationId { get; set; }
}