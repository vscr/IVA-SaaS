namespace IVA.HotelManagement.Core.Interfaces;

public sealed record ChannelSupportMail(string Hotel, string Domain, string Summary, string Note);
public interface IChannelSupportNotifier
{
    Task NotifyAsync(ChannelSupportMail message);
}
