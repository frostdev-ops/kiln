// SPDX-License-Identifier: MIT
using Xunit;
namespace Kiln;

public class EquipmentOverlaySettingsTests
{
    [Fact]
    public void OptInSurvivesRestartAndResetRestoresStock()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "{}");
            var stock = PlayerLook.Read(path);
            Assert.False(stock.EquipmentManager);
            Assert.Null(PlayerLook.Save(path, stock with { EquipmentManager = true }));
            Assert.True(PlayerLook.Read(path).EquipmentManager);
            Assert.Null(PlayerLook.Save(path, stock));
            Assert.False(PlayerLook.Read(path).EquipmentManager);
        }
        finally { File.Delete(path); }
    }
}
