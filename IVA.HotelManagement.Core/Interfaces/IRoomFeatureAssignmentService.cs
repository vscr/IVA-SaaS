using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Enums;

namespace IVA.HotelManagement.Core.Interfaces;

public interface IRoomFeatureAssignmentService
{
    Task<List<RoomFeatureAssignmentDto>> GetRoomAssignmentsAsync(int roomId, FeatureKind? kind = null, string? langCode = null);
    Task<List<FeatureCatalogDto>> GetAvailableFeaturesAsync(int roomId, FeatureKind kind);
    Task<int> AssignAsync(int roomId, int featureId, int quantity = 1);
    Task AssignManyAsync(int roomId, IEnumerable<int> featureIds);
    Task UpdateQuantityAsync(int roomFeatureId, int quantity);
    Task UnassignAsync(int roomFeatureId);
    Task ReorderAsync(List<int> orderedRoomFeatureIds);
}