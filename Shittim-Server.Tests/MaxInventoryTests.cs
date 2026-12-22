using System.Collections.Concurrent;
using System.Reflection;
using AutoMapper;
using BlueArchiveAPI.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Schale.Data;
using Schale.Data.GameModel;
using Schale.FlatData;
using Shittim.Commands;
using Shittim.GameMasters;
using Shittim.Services.Client;
using Shittim.Services.IrcClient;
using Xunit;

namespace Shittim_Server.Tests;

public class MaxInventoryTests
{
    [Fact]
    public async Task CharacterCommandAddsStudentOwnedByAnotherAccount()
    {
        var path = Path.Combine(Path.GetTempPath(), $"shittim-character-command-{Guid.NewGuid():N}.sqlite3");
        var oldCharacters = CharacterGM.characterExcel;
        var oldLevels = CharacterGM.characterLevelExcel;
        try
        {
            CharacterGM.characterExcel = [new CharacterExcelT { Id = 10020, DefaultStarGrade = 3 }];
            CharacterGM.characterLevelExcel = [new CharacterLevelExcelT()];
            var factory = new Factory(path);
            using (var db = factory.CreateDbContext())
            {
                db.Database.EnsureCreated();
                db.Accounts.AddRange(new AccountDBServer { ServerId = 1, Nickname = "First" }, new AccountDBServer { ServerId = 2, Nickname = "Second" });
                db.Characters.Add(new CharacterDBServer(1, 10020));
                db.SaveChanges();
            }

            if (CommandFactory.commands.Count == 0) CommandFactory.LoadCommands();
            var connection = new Connection(factory, new ExcelTableService()) { AccountServerId = 2 };
            await CommandFactory.CreateCommand("character", connection, ["add", "10020", "barebone"])!.Execute();
            Assert.Contains("10020 added!", connection.Messages);

            using var result = factory.CreateDbContext();
            Assert.Equal(2, result.Characters.Count(x => x.UniqueId == 10020));
            Assert.Single(result.Characters, x => x.AccountServerId == 2 && x.UniqueId == 10020);

            connection.Messages.Clear();
            await CommandFactory.CreateCommand("character", connection, ["show"])!.Execute();
            Assert.Single(connection.Messages, x => x == "Character ID: 10020");
        }
        finally
        {
            CharacterGM.characterExcel = oldCharacters;
            CharacterGM.characterLevelExcel = oldLevels;
            SqliteConnection.ClearAllPools();
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public async Task MaxUpdatesExistingGearAndCreatesMissingGearOnce()
    {
        var path = Path.Combine(Path.GetTempPath(), $"shittim-max-{Guid.NewGuid():N}.sqlite3");
        var factory = new Factory(path);
        try
        {
            long firstId;
            long oldEquipmentId;
            long oldGearId;
            using (var db = factory.CreateDbContext())
            {
                db.Database.EnsureCreated();
                db.Accounts.Add(new AccountDBServer { ServerId = 1, Nickname = "Sensei" });
                var first = new CharacterDBServer(1, 10020);
                var second = new CharacterDBServer(1, 10021);
                db.Characters.AddRange(first, second);
                db.SaveChanges();

                var equipment = new EquipmentDBServer { AccountServerId = 1, UniqueId = 100, BoundCharacterServerId = first.ServerId, StackCount = 1 };
                var gear = new GearDBServer { AccountServerId = 1, UniqueId = 200, BoundCharacterServerId = first.ServerId, Tier = 2 };
                db.Equipments.Add(equipment);
                db.Gears.Add(gear);
                db.Weapons.Add(new WeaponDBServer { AccountServerId = 1, UniqueId = 10020, BoundCharacterServerId = first.ServerId, StarGrade = 1, Level = 30 });
                db.SaveChanges();
                first.EquipmentServerIds = [equipment.ServerId, 0, 0, gear.ServerId];
                db.SaveChanges();
                firstId = first.ServerId;
                oldEquipmentId = equipment.ServerId;
                oldGearId = gear.ServerId;
            }

            var tables = new ExcelTableService();
            var cache = (ConcurrentDictionary<Type, object>)typeof(ExcelTableService).GetField("caches", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(tables)!;
            cache[typeof(CharacterWeaponExcelT)] = new List<CharacterWeaponExcelT>
            {
                new() { Id = 10020, MaxLevel = [30, 40, 50, 60] },
                new() { Id = 10021, MaxLevel = [30, 40, 50, 60] }
            };
            cache[typeof(CharacterExcelT)] = new List<CharacterExcelT>
            {
                new() { Id = 10020, EquipmentSlot = [EquipmentCategory.Hat, EquipmentCategory.Badge, EquipmentCategory.Watch] },
                new() { Id = 10021, EquipmentSlot = [EquipmentCategory.Hat, EquipmentCategory.Badge, EquipmentCategory.Watch] }
            };
            cache[typeof(EquipmentExcelT)] = new List<EquipmentExcelT>
            {
                new() { Id = 100, EquipmentCategory = EquipmentCategory.Hat, TierInit = 1, MaxLevel = 20 },
                new() { Id = 101, EquipmentCategory = EquipmentCategory.Hat, TierInit = 10, MaxLevel = 50 },
                new() { Id = 102, EquipmentCategory = EquipmentCategory.Badge, TierInit = 10, MaxLevel = 50 },
                new() { Id = 103, EquipmentCategory = EquipmentCategory.Watch, TierInit = 10, MaxLevel = 50 }
            };
            cache[typeof(CharacterGearExcelT)] = new List<CharacterGearExcelT>
            {
                new() { Id = 200, CharacterId = 10020, Tier = 2, MaxLevel = 50 },
                new() { Id = 201, CharacterId = 10021, Tier = 2, MaxLevel = 50 }
            };

            var connection = new Connection(factory, tables);
            await InventoryGM.AddAllWeapons(connection, "max");
            await InventoryGM.AddAllEquipment(connection, "max");
            await InventoryGM.AddAllGears(connection, "max");
            await InventoryGM.AddAllWeapons(connection, "max");
            await InventoryGM.AddAllEquipment(connection, "max");
            await InventoryGM.AddAllGears(connection, "max");

            using var result = factory.CreateDbContext();
            var weapons = result.Weapons.OrderBy(x => x.BoundCharacterServerId).ToList();
            Assert.Equal(2, weapons.Count);
            Assert.All(weapons, x => { Assert.Equal(4, x.StarGrade); Assert.Equal(60, x.Level); });

            var equipmentRows = result.Equipments.ToList();
            Assert.Equal(6, equipmentRows.Count);
            var characters = result.Characters.OrderBy(x => x.UniqueId).ToList();
            Assert.Equal(firstId, characters[0].ServerId);
            Assert.Equal(oldEquipmentId, characters[0].EquipmentServerIds[0]);
            Assert.Equal(oldGearId, characters[0].EquipmentServerIds[3]);
            Assert.Equal(2, result.Gears.Count());
            Assert.All(characters, x => Assert.Contains(result.Gears, g => g.ServerId == x.EquipmentServerIds[3] && g.BoundCharacterServerId == x.ServerId && g.Level == 50 && g.Tier == 2));
            Assert.All(characters, x => Assert.All(x.EquipmentServerIds.Take(3), id => Assert.Contains(equipmentRows, e => e.ServerId == id && e.BoundCharacterServerId == x.ServerId && e.Level == 50 && e.Tier == 10)));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public async Task MaxCharacterKeepsRequestedStarGradeOnCreateAndUpdate()
    {
        var path = Path.Combine(Path.GetTempPath(), $"shittim-max-character-{Guid.NewGuid():N}.sqlite3");
        var oldCharacters = CharacterGM.characterExcel;
        var oldLevels = CharacterGM.characterLevelExcel;
        var oldWeapons = CharacterGM.weaponExcel;
        var oldEquipment = CharacterGM.equipmentExcel;
        var oldGears = CharacterGM.uniqueGearExcel;
        try
        {
            CharacterGM.characterExcel = [new CharacterExcelT { Id = 10020, DefaultStarGrade = 3, EquipmentSlot = [EquipmentCategory.Hat] }];
            CharacterGM.characterLevelExcel = Enumerable.Range(1, 90).Select(_ => new CharacterLevelExcelT()).ToList();
            CharacterGM.weaponExcel = [new CharacterWeaponExcelT { Id = 10020, MaxLevel = [30, 40, 50, 60] }];
            CharacterGM.equipmentExcel = [new EquipmentExcelT { Id = 101, EquipmentCategory = EquipmentCategory.Hat, TierInit = 10, MaxLevel = 50 }];
            CharacterGM.uniqueGearExcel = [new CharacterGearExcelT { Id = 200, CharacterId = 10020, Tier = 2, MaxLevel = 50 }];

            using var db = new Factory(path).CreateDbContext();
            db.Database.EnsureCreated();
            var account = new AccountDBServer { ServerId = 1, Nickname = "Sensei" };
            db.Accounts.Add(account);
            db.SaveChanges();

            await CharacterGM.AddCharacter(db, account, 10020, "max");
            var character = db.Characters.Single();
            Assert.Equal(5, character.StarGrade);
            Assert.Equal(4, db.Weapons.Single().StarGrade);
            Assert.Equal(60, db.Weapons.Single().Level);
            Assert.Equal(50, db.Equipments.Single().Level);
            Assert.Equal(50, db.Gears.Single().Level);
            Assert.Equal(db.Gears.Single().ServerId, character.EquipmentServerIds[3]);

            character.StarGrade = 1;
            db.SaveChanges();
            await CharacterGM.AddCharacter(db, account, 10020, "max");
            Assert.Equal(5, db.Characters.Single().StarGrade);
            Assert.Single(db.Weapons);
            Assert.Single(db.Equipments);
            Assert.Single(db.Gears);
            Assert.Equal(db.Gears.Single().ServerId, character.EquipmentServerIds[3]);
        }
        finally
        {
            CharacterGM.characterExcel = oldCharacters;
            CharacterGM.characterLevelExcel = oldLevels;
            CharacterGM.weaponExcel = oldWeapons;
            CharacterGM.equipmentExcel = oldEquipment;
            CharacterGM.uniqueGearExcel = oldGears;
            SqliteConnection.ClearAllPools();
            if (File.Exists(path)) File.Delete(path);
        }
    }

    private class Factory(string path) : IDbContextFactory<SchaleDataContext>
    {
        public SchaleDataContext CreateDbContext() => new(new DbContextOptionsBuilder<SchaleDataContext>().UseSqlite($"Data Source={path}").Options);
    }

    private class Connection(IDbContextFactory<SchaleDataContext> context, ExcelTableService tables) : IClientConnection
    {
        public IDbContextFactory<SchaleDataContext> Context { get; set; } = context;
        public IMapper Mapper { get; set; } = null!;
        public ExcelTableService ExcelTableService { get; set; } = tables;
        public long AccountServerId { get; set; } = 1;
        public List<string> Messages { get; } = [];
        public Task SendChatMessage(string text) { Messages.Add(text); return Task.CompletedTask; }
        public Task SendChatMessage(string text, string nickname, long pfpCharacterId, long stickerId, IrcMessageType messageType) => Task.CompletedTask;
        public Task SendEmote(long stickerId) => Task.CompletedTask;
    }
}
