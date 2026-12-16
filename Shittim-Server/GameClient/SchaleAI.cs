using AutoMapper;
using Microsoft.EntityFrameworkCore;
using BlueArchiveAPI.Services;
using Schale.Data;
using Shittim_Server.Services;

namespace Shittim_Server.GameClient
{
    public class SchaleAI : IGameClient
    {
        private readonly IDbContextFactory<SchaleDataContext> contextFactory;
        private readonly ExcelTableService excelTableService;
        private readonly IMapper mapper;
        private readonly CafeManager cafeManager;

        public static string AccountDevId = "schaleLoveSENSEI";
        public static string AccountName = "Schale";

        public static long AccountId;

        public SchaleAI(IDbContextFactory<SchaleDataContext> contextFactory, ExcelTableService excelTableService, IMapper mapper, CafeManager cafeManager)
        {
            this.contextFactory = contextFactory;
            this.excelTableService = excelTableService;
            this.mapper = mapper;
            this.cafeManager = cafeManager;
        }

        public async Task InitializeSchale()
        {
            await using var context = await contextFactory.CreateDbContextAsync();

            var account = await GameClientHelper.CreateAIClient(context, AccountName, AccountDevId);
            AccountId = account.ServerId;

            await SchaleService.CreateArenaEchelonDB(context, account);
            await cafeManager.PrepareGuestCafe(context, account);

            SchaleService.CreateBatchAssistCharacterDB(excelTableService, mapper);
        }
    }
}
