using System.ComponentModel.DataAnnotations;
using Schale.FlatData;

namespace Schale.Data.GameModel;

public class CafeLayoutDBServer
{
    [Key]
    public long ServerId { get; set; }
    public long AccountServerId { get; set; }
    public int SlotId { get; set; }
    public string? PresetName { get; set; }
    public List<CafeLayoutPlacement> Furniture { get; set; } = [];
}

public class CafeLayoutPlacement
{
    public long FurnitureId { get; set; }
    public FurnitureLocation Location { get; set; }
    public float PositionX { get; set; }
    public float PositionY { get; set; }
    public float Rotation { get; set; }
}
