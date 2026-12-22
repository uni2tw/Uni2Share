using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using NLog;
using WhatSearch.Core;
using WhatSearch.Services;

namespace WhatSearch.Middlewares
{
    /// <summary>
    /// 國家白名單：config 的 access.allowCountries 有值時，來源 IP 不在這些國家（或查不到國家）的請求回 403（不附內容），
    /// 不回任何內容、也不進異常請求與黑名單的記錄。本機、內網位址與 access.allowIps 裡的 IP／網段永遠放行；國家資料還沒載入時不擋。
    /// 判斷失敗就放行，不能因為這道檢查壞掉讓整個站打不開
    /// </summary>
    public class CountryFenceMiddleware
    {
        private static readonly Logger logger = LogManager.GetCurrentClassLogger();
        private static long rejected;
        private static long lastLogTicks;
        private static readonly object statLock = new object();
        private static DateTime todayDate;
        private static long todayCount;
        private static string lastIp;
        private static string lastCountry;
        private static DateTime? lastTime;

        /// <summary>被擋次數統計（從程式啟動起算，重新啟動就歸零）：累計、今天、最近一筆的 IP／國家／時間</summary>
        public static FenceStats GetStats()
        {
            lock (statLock)
            {
                return new FenceStats
                {
                    Total = Interlocked.Read(ref rejected),
                    Today = todayDate == DateTime.Today ? todayCount : 0,
                    LastIp = lastIp,
                    LastCountry = lastCountry,
                    LastTime = lastTime
                };
            }
        }

        private readonly RequestDelegate _next;
        private readonly IIpCountryService service = Ioc.Get<IIpCountryService>();

        public CountryFenceMiddleware(RequestDelegate next)
        {
            _next = next;
        }

        public async Task Invoke(HttpContext context)
        {
            bool blocked = false;
            try
            {
                SystemConfig config = Ioc.GetConfig();
                var allow = config.Access == null ? null : config.Access.AllowCountries;
                if (allow != null && allow.Count > 0 && service.GetInfo().Loaded)
                {
                    string ip = ClientIpResolver.Resolve(context, config.Abnormal == null ? null : config.Abnormal.TrustedProxies);
                    if (string.IsNullOrEmpty(ip) == false && service.IsPrivate(ip) == false && ClientIpResolver.InList(ip, config.Access.AllowIps) == false)
                    {
                        string cc = service.Lookup(ip);
                        blocked = cc == null || allow.Any(a => string.Equals(a == null ? null : a.Trim(), cc, StringComparison.OrdinalIgnoreCase)) == false;
                        // 帶有效 AI 代理人 token 的請求不管哪個國家都放行；token 不對的照樣被擋，不洩漏任何訊息
                        if (blocked)
                        {
                            string bearer = UserAuthenticationMiddleware.BearerToken(context);
                            if (bearer != null && Ioc.Get<WhatSearch.Services.Interfaces.IUserService>().FindAgentByToken(bearer) != null)
                            {
                                blocked = false;
                            }
                        }
                        if (blocked)
                        {
                            Record(ip, cc);
                        }
                    }
                }
            }
            catch (Exception)
            {
            }
            if (blocked)
            {
                // 回 403 而不是中斷連線：經反向代理時中斷會變成 502，看起來像站台故障
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                context.Response.ContentLength = 0;
                return;
            }
            await _next(context);
        }

        /// <summary>累計被擋次數；最多每分鐘寫一行記錄（含最近一個被擋的 IP 與國家），避免被掃描器刷爆記錄檔</summary>
        static void Record(string ip, string cc)
        {
            long total = Interlocked.Increment(ref rejected);
            lock (statLock)
            {
                if (todayDate != DateTime.Today)
                {
                    todayDate = DateTime.Today;
                    todayCount = 0;
                }
                todayCount++;
                lastIp = ip;
                lastCountry = cc;
                lastTime = DateTime.Now;
            }
            long now = DateTime.UtcNow.Ticks;
            long last = Interlocked.Read(ref lastLogTicks);
            if (now - last >= TimeSpan.TicksPerMinute && Interlocked.CompareExchange(ref lastLogTicks, now, last) == last)
            {
                logger.Info("國家白名單已擋 {0} 次（最近一筆：{1} / {2}）", total, ip, cc ?? "查不到國家");
            }
        }
    }

    public class FenceStats
    {
        public long Total { get; set; }
        public long Today { get; set; }
        public string LastIp { get; set; }
        public string LastCountry { get; set; }
        public DateTime? LastTime { get; set; }
    }
}
