using BlueArchiveAPI.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Schale.Data;
using Schale.Data.GameModel;
using Schale.MX.GameLogic.DBModel;
using Schale.MX.NetworkProtocol;
using Shittim_Server.Managers;
using Xunit;

namespace Shittim_Server.Tests;

public class EquipmentEquipContractTests
{
    [Fact]
    public void EquipResponseCarriesTheRemovedEquipmentId()
    {
        var packet = JObject.Parse(JsonConvert.SerializeObject(new EquipmentItemEquipResponse
        {
            CharacterDB = new CharacterDB { ServerId = 45, EquipmentServerIds = [123] },
            EquipmentDBs = [new EquipmentDB { ServerId = 123 }],
            RemovedEquipmentServerId = 123
        }));

        Assert.Equal(123, (long)packet["RemovedEquipmentServerId"]!);
        Assert.Equal(45, (long)packet["CharacterDB"]!["ServerId"]!);
        Assert.Equal(123, (long)packet["EquipmentDBs"]![0]!["ServerId"]!);
    }

    [Fact]
    public async Task MissingCharacterDoesNotConsumeTheEquipmentStack()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<SchaleDataContext>().UseSqlite(connection).Options;
        using var db = new SchaleDataContext(options);
        await db.Database.EnsureCreatedAsync();
        var account = new AccountDBServer { ServerId = 1, Nickname = "Sensei" };
        var stack = new EquipmentDBServer { AccountServerId = 1, UniqueId = 100, StackCount = 1 };
        db.Accounts.Add(account);
        db.Equipments.Add(stack);
        await db.SaveChangesAsync();

        var manager = new EquipmentManager(new ExcelTableService(), null!, null!);
        var request = new EquipmentItemEquipRequest { EquipmentServerId = stack.ServerId, CharacterServerId = 100, SlotIndex = 0 };
        var error = await Assert.ThrowsAsync<WebAPIException>(() => manager.EquipmentEquip(db, account, request));
        Assert.Equal(WebAPIErrorCode.CharacterNotFound, error.ErrorCode);

        db.ChangeTracker.Clear();
        Assert.Equal(stack.ServerId, Assert.Single(db.Equipments).ServerId);
        var character = new CharacterDBServer(1, 10020);
        db.Characters.Add(character);
        await db.SaveChangesAsync();
        request.CharacterServerId = character.ServerId;
        var (_, _, equipped) = await manager.EquipmentEquip(db, account, request);

        db.ChangeTracker.Clear();
        Assert.Equal(equipped.ServerId, Assert.Single(db.Equipments).ServerId);
        Assert.Equal(equipped.ServerId, db.Characters.Single().EquipmentServerIds[0]);
    }
}
