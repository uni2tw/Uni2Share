using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using WhatSearch.Services;
using NLog;
using NLog.Web;
using System;
using System.IO;
using WhatSearch.Core;
using WhatSearch.Middlewares;
using WhatSearch.Utility;

namespace WhatSearch
{
    public class Startup
    {
        static ILogger logger = LogManager.GetCurrentClassLogger();

        public Startup(IWebHostEnvironment env)
        {
            logger.Info("Startup");
        }

        public void ConfigureServices(IServiceCollection services)
        {
            //services.AddCors(cfg =>
            //{
            //    cfg.AddPolicy("AllowMyOrigin",
            //        builder => builder.WithOrigins("http://localhost:7777", "http://uni2.tw:7777"));
            //});

            //.net 5 mvc setting
            services.AddControllers()                                
                .AddJsonOptions(options => options.JsonSerializerOptions.PropertyNameCaseInsensitive = true);

            services.AddControllersWithViews()
                .AddJsonOptions(options => options.JsonSerializerOptions.PropertyNameCaseInsensitive = true);

            services.AddRazorPages()
                .AddJsonOptions(options => options.JsonSerializerOptions.PropertyNameCaseInsensitive = true);

            //services.AddMvc((options) => { options.SerializerOptions.WriteIndented = true; })
            //    .AddJsonOptions(options =>
            //    {
            //        options.SerializerSettings.Formatting = Formatting.Indented;
            //        options.SerializerSettings.ContractResolver
            //            = new CamelCasePropertyNamesContractResolver();
            //    });
            services.AddHttpContextAccessor();
        }

        public void Configure(IApplicationBuilder app, IWebHostEnvironment env, IHostApplicationLifetime appLifetime)
        {
            var config = Ioc.GetConfig();
            config.ContentRootPath = env.ContentRootPath;
            if (env.IsDevelopment())
            {
                app.UseDeveloperExceptionPage();
            }
            else
            {
                app.UseExceptionHandler(new ExceptionHandlerOptions()
                {                     
                    ExceptionHandler = async context =>
                    {
                        var errorFeature = context.Features.Get<IExceptionHandlerFeature>();
                        var exception = errorFeature.Error;
                        NLog.LogManager.GetLogger("Unhandled").Error(exception);
                        dynamic problemDetails = new
                        {
                            Title = "An unexpected error occurred!",
                            Status = 500,
                            Detail = exception.ToString()
                        };
                        context.Response.StatusCode = 500;
                        context.Response.WriteAsync(exception.ToString());
                        //context.Response.Redirect("/error");
                    }
                });
            }

            // 正常關閉（Ctrl+C、服務停止、/admin/shutdown）時，把播放監控還沒寫檔的統計補存，並中止轉檔中的 ffmpeg（MKV 轉檔與 FLAC 轉 MP3）。
            // 用強制結束行程的方式關站不會走到這裡，靠定期存檔（monitor.flushSeconds）兜底
            appLifetime.ApplicationStopping.Register(() =>
            {
                try { Ioc.Get<IBlacklistService>().Flush(); }
                catch (Exception ex) { NLog.LogManager.GetLogger("Shutdown").Warn(ex, "關閉時補存黑名單失敗"); }
                try { Ioc.Get<IVideoConvertService>().Shutdown(); }
                catch (Exception ex) { NLog.LogManager.GetLogger("Shutdown").Warn(ex, "關閉時中止轉檔失敗"); }
                try { Ioc.Get<ITranscodeService>().Shutdown(); }
                catch (Exception ex) { NLog.LogManager.GetLogger("Shutdown").Warn(ex, "關閉時中止 FLAC 轉檔失敗"); }
                try { Ioc.Get<IPlaybackMonitorService>().Flush(); }
                catch (Exception ex) { NLog.LogManager.GetLogger("Shutdown").Warn(ex, "關閉時補存播放監控失敗"); }
            });

            // 國家白名單最先：不在允許國家的請求回 403
            app.UseMiddleware<CountryFenceMiddleware>();

            // 黑名單：被擋的請求回 403，不進入後面任何處理
            app.UseMiddleware<BlacklistMiddleware>();

            // 放在最前面，才看得到靜態檔也找不到的請求
            app.UseMiddleware<AbnormalRequestMiddleware>();

            app.UseStaticFiles(new StaticFileOptions
            {                 
                RequestPath = new PathString("/assets"),
                ServeUnknownFileTypes = false
            });

            app.UseMiddleware<UserTrackingMiddleware>();

            app.UseMiddleware<CustomSecurityHeadersMiddleware>();
            app.UseMiddleware<UserAuthenticationMiddleware>();
            app.UseMiddleware<ActivityMiddleware>();
            app.UseMiddleware<PlaybackLogMiddleware>();
            app.UseMiddleware<PlaybackMonitorMiddleware>();
            //app.MapWhen(context => context.Request.Path.ToString().EndsWith(".md"),
            //    appBuilder =>
            //    {
            //        appBuilder.UseCustomHanlderMiddleware();
            //    });
            app.MapWhen(context => context.Request.Path.ToString() == "/about",
                appBuilder =>
                {
                    appBuilder.UseCustomHanlderMiddleware();
                });
            
            WebContext.Configure(app.ApplicationServices
                                  .GetRequiredService<IHttpContextAccessor>());

            app.UseRouting();
            app.UseEndpoints(configure =>
            {
                configure.MapControllers();
            });

            
        }

    }

}
