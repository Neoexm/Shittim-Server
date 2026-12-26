using AutoMapper;
using BlueArchiveAPI.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Schale.Data;
using Schale.Data.GameModel;
using Schale.FlatData;
using Schale.MX.GameLogic.DBModel;
using Shittim.Commands;
using Shittim.Services.Client;
using Shittim.Services.IrcClient;
using Xunit;

namespace Shittim_Server.Tests;

public class AccountDataImportTests
{
    [Fact]
    public async Task ExportedAccountCanBeImportedIntoTwoOtherAccounts()
    {
        var path = Path.Combine(Path.GetTempPath(), $"shittim-import-{Guid.NewGuid():N}.sqlite3");
        var save = $"import-test-{Guid.NewGuid():N}.json";
        var factory = new Factory(path);
        try
        {
            using (var db = factory.CreateDbContext())
            {
                db.Database.EnsureCreated();
                foreach (var id in new long[] { 1, 2, 3 })
                {
                    db.Accounts.Add(new AccountDBServer { ServerId = id, Nickname = $"Sensei{id}", Level = id == 1 ? 90 : 1 });
                    db.AccountAttachments.Add(new AccountAttachmentDBServer { AccountServerId = id });
                    db.StickerBooks.Add(new StickerBookDBServer { AccountServerId = id });
                    db.Currencies.Add(new AccountCurrencyDBServer
                    {
                        AccountServerId = id,
                        CurrencyDict = new() { [CurrencyTypes.Gem] = id == 1 ? 24000 : 0, [CurrencyTypes.ActionPoint] = id == 1 ? 56 : 0 },
                        // the source clock runs ahead of this server, which used to make recharge subtract
                        UpdateTimeDict = new() { [CurrencyTypes.ActionPoint] = DateTime.Now.AddDays(id == 1 ? 30 : 0) },
                    });
                }
                db.SaveChanges();

                var weaponless = new CharacterDBServer(1, 10000);
                var leader = new CharacterDBServer(1, 10020);
                db.Characters.AddRange(weaponless, leader);
                db.Characters.Add(new CharacterDBServer(2, 10020));
                db.Items.AddRange(new ItemDBServer { AccountServerId = 1, UniqueId = 1, StackCount = 11 }, new ItemDBServer { AccountServerId = 1, UniqueId = 2, StackCount = 22 });
                // same item already on the target, so the import has to replace it and not merge onto the doomed row
                db.Items.Add(new ItemDBServer { AccountServerId = 2, UniqueId = 1, StackCount = 500 });
                var equipment = new EquipmentDBServer { AccountServerId = 1, UniqueId = 1000, StackCount = 1, Level = 5, Tier = 2 };
                db.Equipments.Add(equipment);
                db.SaveChanges();

                equipment.BoundCharacterServerId = leader.ServerId;
                leader.EquipmentServerIds = [equipment.ServerId, 0, 0];
                db.Accounts.Single(x => x.ServerId == 1).RepresentCharacterServerId = leader.ServerId;
                db.Echelons.Add(new EchelonDBServer
                {
                    AccountServerId = 1, EchelonType = EchelonType.Adventure, EchelonNumber = 1, LeaderServerId = leader.ServerId,
                    MainSlotServerIds = [leader.ServerId, weaponless.ServerId, 0, 0], SupportSlotServerIds = [0, 0], SkillCardMulliganCharacterIds = [],
                });
                db.ScenarioHistories.Add(new ScenarioHistoryDBServer { AccountServerId = 1, ScenarioUniqueId = 777 });
                db.MomoTalkOutLines.Add(new MomoTalkOutLineDBServer { AccountServerId = 1, CharacterDBId = leader.ServerId, CharacterId = 10020, LatestMessageGroupId = 301, ScheduleIds = [300] });
                db.MomoTalkChoices.Add(new MomoTalkChoiceDBServer { AccountServerId = 1, CharacterDBId = leader.ServerId, MessageGroupId = 301, ChosenMessageId = 302 });
                db.MemoryLobbies.Add(new MemoryLobbyDBServer { AccountServerId = 1, MemoryLobbyUniqueId = 10020 });
                db.Accounts.Single(x => x.ServerId == 1).ContentInfo.SNSPosts.Add(new SNSPostDB { SNSId = 1, PostId = 2, ReadDate = new DateTime(2026, 12, 5) });
                db.CampaignStageHistories.Add(new CampaignStageHistoryDBServer { AccountServerId = 1, StageUniqueId = 1011101 });
                db.SaveChanges();
            }

            if (CommandFactory.commands.Count == 0) CommandFactory.LoadCommands();
            await Run(factory, 1, "export", save);
            await Run(factory, 2, "load", save);
            await Run(factory, 3, "load", save);

            using var result = factory.CreateDbContext();
            foreach (var id in new long[] { 2, 3 })
            {
                var account = result.Accounts.Single(x => x.ServerId == id);
                Assert.Equal(90, account.Level);
                Assert.Equal([10000, 10020], result.Characters.Where(x => x.AccountServerId == id).Select(x => x.UniqueId).OrderBy(x => x).ToList());
                var leader = result.Characters.Single(x => x.AccountServerId == id && x.UniqueId == 10020);
                Assert.Equal(leader.ServerId, account.RepresentCharacterServerId);
                Assert.Equal(leader.ServerId, result.Echelons.Single(x => x.AccountServerId == id).LeaderServerId);
                Assert.Equal(result.Equipments.Single(x => x.AccountServerId == id).ServerId, leader.EquipmentServerIds[0]);
                Assert.Equal([11, 22], result.Items.Where(x => x.AccountServerId == id).OrderBy(x => x.UniqueId).Select(x => x.StackCount).ToList());
                var currency = result.Currencies.Single(x => x.AccountServerId == id);
                Assert.Equal(24000, currency.CurrencyDict[CurrencyTypes.Gem]);
                Assert.Equal(56, currency.CurrencyDict[CurrencyTypes.ActionPoint]);
                Assert.True(currency.UpdateTimeDict[CurrencyTypes.ActionPoint] < DateTime.Now.AddDays(1));
                Assert.Equal(777, result.ScenarioHistories.Single(x => x.AccountServerId == id).ScenarioUniqueId);
                var outline = Assert.Single(result.GetAccountMomoTalkOutLines(id));
                Assert.Equal(leader.ServerId, outline.CharacterDBId);
                Assert.Equal(300, Assert.Single(outline.ScheduleIds));
                var choice = Assert.Single(result.GetAccountMomoTalkChoices(id));
                Assert.Equal(leader.ServerId, choice.CharacterDBId);
                Assert.Equal(302, choice.ChosenMessageId);
                Assert.Equal(10020, Assert.Single(result.GetAccountMemoryLobbies(id)).MemoryLobbyUniqueId);
                Assert.Equal(2, Assert.Single(account.ContentInfo.SNSPosts).PostId);
                Assert.Equal(1011101, result.CampaignStageHistories.Single(x => x.AccountServerId == id).StageUniqueId);
            }

            // the source account is only ever read
            Assert.Equal(2, result.Characters.Count(x => x.AccountServerId == 1));
            Assert.Equal(2, result.Items.Count(x => x.AccountServerId == 1));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(path)) File.Delete(path);
            var file = Path.Combine(AccountDataCommand.accountDataDir, save);
            if (File.Exists(file)) File.Delete(file);
        }
    }

    private static async Task Run(Factory factory, long account, string operation, string file)
    {
        var connection = new Connection(factory) { AccountServerId = account };
        await CommandFactory.CreateCommand("accountdata", connection, [operation, file])!.Execute();
        if (operation == "load")
            Assert.Contains(connection.Messages, x => x.StartsWith("Successfully"));
    }

    private class Connection(IDbContextFactory<SchaleDataContext> factory) : IClientConnection
    {
        public IDbContextFactory<SchaleDataContext> Context { get; set; } = factory;
        public IMapper Mapper { get; set; } = new MapperConfiguration(x => x.AddMaps(typeof(SchaleDataContext).Assembly), NullLoggerFactory.Instance).CreateMapper();
        public ExcelTableService ExcelTableService { get; set; } = null!;
        public long AccountServerId { get; set; }
        public List<string> Messages { get; } = [];
        public Task SendChatMessage(string text) { Messages.Add(text); return Task.CompletedTask; }
        public Task SendChatMessage(string text, string nickname, long pfpCharacterId, long stickerId, IrcMessageType messageType) => SendChatMessage(text);
        public Task SendEmote(long stickerId) => Task.CompletedTask;
    }

    private class Factory(string path) : IDbContextFactory<SchaleDataContext>
    {
        public SchaleDataContext CreateDbContext() => new(new DbContextOptionsBuilder<SchaleDataContext>().UseSqlite($"Data Source={path}").Options);
    }
}
