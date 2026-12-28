using Markdig;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using NLog;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Web;
using WhatSearch.Core;
using WhatSearch.Middlewares;
using WhatSearch.Models;
using WhatSearch.Service;
using WhatSearch.Services;
using WhatSearch.Services.Interfaces;
using WhatSearch.Utilities;
using WhatSearch.Utility;
using WhatSearch.WebAPIs.Filters;

namespace WhatSearch.WebAPIs
{
    [ApiController]
    public class HomeAPIController : Controller
    {
        ISearchSercice searchService = Ioc.Get<ISearchSercice>();
        IFolderIdManager fimgr = Ioc.Get<IFolderIdManager>();
        IMainService mainService = Ioc.Get<IMainService>();
        IFavoriteService favoriteService = Ioc.Get<IFavoriteService>();
        IPlayStatService playStatService = Ioc.Get<IPlayStatService>();
        IWatchedService watchedService = Ioc.Get<IWatchedService>();
        IRecentSearchService recentSearchService = Ioc.Get<IRecentSearchService>();
        IActivityService activityService = Ioc.Get<IActivityService>();
        ILoudnessService loudnessService = Ioc.Get<ILoudnessService>();
        ITranscodeService transcodeService = Ioc.Get<ITranscodeService>();
        IRatingService ratingService = Ioc.Get<IRatingService>();
        IUnplayableService unplayableService = Ioc.Get<IUnplayableService>();
        IRelatedService relatedService = Ioc.Get<IRelatedService>();
        IVideoConvertService videoConvertService = Ioc.Get<IVideoConvertService>();
        INewsService newsService = Ioc.Get<INewsService>();
        IAbnormalRequestService abnormalService = Ioc.Get<IAbnormalRequestService>();
        SystemConfig config = Ioc.GetConfig();
        static ILogger logger = LogManager.GetCurrentClassLogger();

        private static readonly MarkdownPipeline TextPreviewMarkdownPipeline =
            new MarkdownPipelineBuilder().UseAdvancedExtensions().Build();

        [HttpPost]
        [Route("api/search")]
        public dynamic Search([FromBody] SearchModel model)
        {
            string q = model.q?.ToLower();
            List<FileInfoView> items = new List<FileInfoView>();
            List<IndexedFileDoc> docs = searchService.Query(q, config.MaxSearchResult);
            HashSet<string> importedDirs = new HashSet<string>();
            string me = RatingViewer();        // 評分是每人一份
            foreach (IndexedFileDoc doc in docs)
            {
                if (importedDirs.Contains(doc.DirectoryName) == false)
                {
                    importedDirs.Add(doc.DirectoryName);
                    FileInfoView fiv = mainService.GetFileInfoView(new DirectoryInfo(doc.DirectoryName));
                    // 資料夾已不存在（索引裡還有舊紀錄）時會是 null，不要放進結果，否則前端的結果畫面會出錯
                    if (fiv != null)
                    {
                        // 和瀏覽列表一樣，把這位使用者的評分星星填進資料夾（動畫、已評分的專輯）
                        if (fiv.Type == Helper.ConstStrings.Folder && string.IsNullOrEmpty(fiv.Id) == false)
                        {
                            try
                            {
                                string childPath = fimgr.GetPath(fiv.Id);
                                ratingService.Apply(fiv, childPath, me);
                                if (fiv.Rateable != true)
                                {
                                    ratingService.ApplyAlbumListRating(fiv, childPath, me);
                                }
                            }
                            catch (Exception ex)
                            {
                                logger.Warn(ex, "搜尋結果填入評分失敗: " + doc.DirectoryName);
                            }
                        }
                        items.Add(fiv);
                    }
                }
            }
            foreach (IndexedFileDoc doc in docs)
            {
                string fileType = Helper.GetFileDocType(Path.GetExtension(doc.Name));
                string efid = fimgr.GetIdByFilePath(doc.FullName);

                string relPath;
                PathUtility.TryGetRelPath(doc.FullName, out relPath);
                items.Add(new FileInfoView
                {
                    Id = efid,
                    Size = Helper.GetReadableByteSize(doc.Length),
                    GetUrl = PathUtility.ToGetUrl(relPath),
                    Title = doc.Name,
                    Modify = doc.LastWriteTime.ToString(),
                    Type = fileType
                });
            }
            return new
            {
                message = "找到 " + items.Count + " 筆.",
                items
            };
        }

        [HttpPost]
        [Route("api/pathId")]
        public dynamic PathId([FromBody] PathIdInputModel model)
        {
            try
            {
                string pathname = Encoding.UTF8.GetString(HttpUtility.UrlDecodeToBytes(model.pathname));
                pathname = pathname.TrimStart("/page/", StringComparison.OrdinalIgnoreCase);

                string efid = fimgr.GetId(pathname);

                return Ok(new { PathId = efid });
            }
            catch (Exception ex)
            {
                return BadRequest("發生錯誤，請稍候再試");
            }
        }

        [HttpPost]
        [Route("api/folder")]
        public dynamic Folder([FromBody] FolderInputModel model)
        {
            List<FileInfoView> items = new ();
            List<FileInfoView> breadcrumbs = new();
            List<DiscGroup> discs = null;
            object currentRating = null;
            object albumNote = null;
            if (model == null || string.IsNullOrEmpty(model.p))
            {
                items.AddRange(mainService.GetRootShareFolders());
                breadcrumbs.AddRange(mainService.GetBreadcrumbs(string.Empty));
            }
            else
            {
                FolderNotFoundResult missing = mainService.ResolveMissingFolder(model.p);
                if (missing != null)
                {
                    // 資料夾不存在（例如改過名）：回傳 200 + notFound，由前端顯示「找不到」畫面與建議
                    return new
                    {
                        notFound = true,
                        id = model.p,
                        message = "找不到資料夾",
                        requested = missing.RequestedPath,
                        nearest = new { id = missing.NearestId, title = missing.NearestTitle },
                        suggestions = missing.Suggestions.Select(x => new { id = x.Id, title = x.Title, score = Math.Round(x.Score, 2) }),
                        items,
                        breadcrumbs = mainService.GetBreadcrumbs(missing.NearestId)
                            .Select(t => new { t.Id, Text = t.Title, Link = t.GetUrl, Type = t.Type })
                    };
                }
                RecordFolderActivity(model.p);
                items.AddRange(mainService.GetFileInfoViewsInTheFolder(model.p));
                breadcrumbs.AddRange(mainService.GetBreadcrumbs(model.p));
                discs = mainService.GetMultiDiscGroups(model.p);
                string folderPath = fimgr.GetPath(model.p);
                string me = RatingViewer();        // 評分是每人一份
                foreach (FileInfoView item in items)
                {
                    if (item.Type == Helper.ConstStrings.Folder)
                    {
                        string childPath = fimgr.GetPath(item.Id);
                        ratingService.Apply(item, childPath, me);
                        if (item.Rateable == true && item.Movie != true)
                        {
                            int related = relatedService.CountForName(Path.GetFileName(childPath.TrimEnd('\\', '/')));
                            item.RelatedCount = related > 0 ? related : (int?)null;
                        }
                        if (item.Rateable != true)
                        {
                            ratingService.ApplyAlbumListRating(item, childPath, me);        // 專輯：已評分的才在列表上顯示星星
                        }
                        else if (item.Movie != true && unplayableService.Get(ratingService.Resolve(Path.GetFileName(childPath.TrimEnd('\\', '/'))).Key) != null)
                        {
                            item.Unplayable = true;        // 動畫：管理者標註過無法播放，列表上顯示提醒
                        }
                    }
                }
                if (ratingService.IsRateable(folderPath))
                {
                    FileInfoView self = new FileInfoView();
                    ratingService.Apply(self, folderPath, me);
                    RatingInfo animeInfo = ratingService.Resolve(new DirectoryInfo(folderPath).Name);
                    UnplayableInfo mark = unplayableService.Get(animeInfo.Key);
                    currentRating = new { id = model.p, name = self.TitlePlain, rating = self.Rating, kind = "anime", related = relatedService.CountForName(animeInfo.Plain), note = ratingService.GetNote(animeInfo.Key, User.Identity.Name), unplayable = mark != null, unplayable_by = mark == null ? null : mark.By, unplayable_time = mark == null ? (long?)null : mark.Time, magnet = User.IsInRole("Admin") && Ioc.Get<IMagnetService>().Enabled };
                }
                else if (ratingService.IsMovieFolder(folderPath))
                {
                    // 電影資料夾：評分與短評（和動畫分開記）；keyword 是改圖搜尋框的預設文字（片名＋年份，只有管理者用得到）
                    DirectoryInfo movieDir = new DirectoryInfo(folderPath);
                    MovieNameParser.Parse(movieDir.Name, movieDir.Parent == null ? null : movieDir.Parent.Name, out string movieTitle, out int? movieYear);
                    RatingInfo movie = ratingService.ResolveMovie(movieDir.Name, me);
                    currentRating = new { id = model.p, name = movie.Plain, keyword = MovieNameParser.BuildKeyword(movieTitle, movieYear), rating = movie.Rating, kind = "movie", note = User.Identity.IsAuthenticated ? ratingService.GetNote(movie.Key, User.Identity.Name) : null, unplayable = false, unplayable_by = (string)null, unplayable_time = (long?)null };
                }
                else if (ratingService.IsAlbumShare(folderPath) && (discs != null || items.Count(t => t.Type == Helper.ConstStrings.Music) >= 2))
                {
                    // 專輯頁（2 首以上音樂，或多片裝的母資料夾）：最上方顯示「我的評分」
                    RatingInfo album = ratingService.ResolveAlbum(new DirectoryInfo(folderPath).Name, me);
                    currentRating = new { id = model.p, name = album.Plain, rating = album.Rating, kind = "album", unplayable = false, unplayable_by = (string)null, unplayable_time = (long?)null };
                    albumNote = BuildAlbumNote(folderPath);
                }
            }
            //pushState會用到url
            string folderUrl = PathUtility.GetRelativePath(fimgr.GetPath(model.p));
            // 登入者的排序選擇跟著清單一起回傳：空字串＝沒選過（用預設），null＝未登入（前端用瀏覽器記的）
            string sort = User.Identity.IsAuthenticated ? Ioc.Get<ISortPrefService>().Get(User.Identity.Name, folderUrl) ?? "" : null;
            return new
            {
                id = model.p,
                url = folderUrl,
                sort,
                message = "找到 " + items.Count + " 筆.",
                items,
                discs = discs == null ? null : discs.Select(d => new { id = d.Id, no = d.No, title = d.Title, items = d.Items }),
                current = currentRating,
                note = albumNote,
                breadcrumbs = breadcrumbs.Select(t => new { t.Id, Text = t.Title, Link = t.GetUrl, Type = t.Type })
            };
        }

        /// <summary>管理者在動畫資料夾貼磁力連結：新增一個下載任務（下載到暫存，完成後影片與字幕搬進這個資料夾）。前端只送資料夾 id，路徑由伺服器自己查</summary>
        [HttpPost]
        [Route("api/magnet")]
        [UserAuthorize]
        public IActionResult AddMagnet([FromBody] MagnetInputModel model)
        {
            if (User.IsInRole("Admin") == false)
            {
                return StatusCode(403);
            }
            IMagnetService magnet = Ioc.Get<IMagnetService>();
            if (magnet.Enabled == false)
            {
                return BadRequest("還沒啟用磁力下載");
            }
            string folderPath = string.IsNullOrEmpty(model?.id) ? null : fimgr.GetPath(model.id);
            if (string.IsNullOrEmpty(folderPath) || Directory.Exists(folderPath) == false)
            {
                return NotFound("找不到這個資料夾");
            }
            if (ratingService.IsRateable(folderPath) == false)
            {
                return BadRequest("只能下載到動畫資料夾");
            }
            MagnetJob job = magnet.Enqueue(model.id, folderPath, model.magnet, User.Identity.Name, out string error);
            if (job == null)
            {
                return BadRequest(error);
            }
            logger.Info("磁力下載 新增 by={0} folder={1} hash={2}", User.Identity.Name, folderPath, job.Hash);
            return Ok(MagnetView(job));
        }

        /// <summary>這個資料夾的磁力下載任務（含最近結束的），管理者用；畫面每幾秒來問一次進度</summary>
        [HttpGet]
        [Route("api/magnetjobs")]
        [UserAuthorize]
        public IActionResult MagnetJobs([FromQuery] string id)
        {
            if (User.IsInRole("Admin") == false)
            {
                return StatusCode(403);
            }
            IMagnetService magnet = Ioc.Get<IMagnetService>();
            string folderPath = string.IsNullOrEmpty(id) ? null : fimgr.GetPath(id);
            if (string.IsNullOrEmpty(folderPath))
            {
                return NotFound("找不到這個資料夾");
            }
            return Ok(new { enabled = magnet.Enabled, jobs = magnet.GetJobs(folderPath).Select(MagnetView) });
        }

        [HttpPost]
        [Route("api/magnetcancel")]
        [UserAuthorize]
        public IActionResult CancelMagnet([FromBody] MagnetInputModel model)
        {
            if (User.IsInRole("Admin") == false)
            {
                return StatusCode(403);
            }
            bool ok = model != null && Ioc.Get<IMagnetService>().Cancel(model.id);
            return ok ? Ok(new { ok = true }) : NotFound("找不到這個任務");
        }

        static object MagnetView(MagnetJob j)
        {
            return new { id = j.Id, state = j.State, name = j.Name, progress = j.Progress, done = j.DoneBytes, total = j.TotalBytes, rate = j.Rate, peers = j.Peers, error = j.Error, moved = j.Moved, by = j.By, created = j.Created, finished = j.Finished };
        }

        /// <summary>
        /// 動畫資料夾的封面圖（匯出評分圖用）：資料夾裡的 cover／folder 圖片檔，沒有就取前幾部影片（專輯是音樂）內嵌的封面。
        /// 只服務可評分的動畫資料夾與專輯頁；需要登入才能看的分享根，沒登入一律 404。沒有封面也是 404（前端改畫名稱色塊）。
        /// </summary>
        [HttpGet]
        [Route("api/foldercover")]
        public dynamic FolderCover([FromQuery] string id)
        {
            string folderPath = string.IsNullOrEmpty(id) ? string.Empty : fimgr.GetPath(id);
            if (string.IsNullOrEmpty(folderPath) || Directory.Exists(folderPath) == false || IsCoverFolder(id, folderPath) == false)
            {
                return NotFound();
            }
            // 和 /get/ 一樣，沒登入不給封面
            if (User.Identity.IsAuthenticated == false)
            {
                return NotFound();
            }
            WhatSearch.Services.FolderCover cover = Ioc.Get<IFolderCoverService>().Find(folderPath);
            if (cover == null)
            {
                return NotFound();
            }
            Response.Headers["Cache-Control"] = "no-store";
            return this.File(cover.Data, cover.MimeType);
        }

        [HttpGet]
        [Route("get/{*pathInfo}")]
        [UserAuthorize]
        public dynamic GetFile(string pathInfo, [FromQuery] bool preview = false, [FromQuery] bool cover = false,
            [FromQuery] bool subtitle = false, [FromQuery] bool subtitleTracks = false, [FromQuery] int track = 0,
            [FromQuery] bool mp3 = false, [FromQuery] bool download = false)
        {
            string targetPath;
            if (PathUtility.TryGetAbsolutePath("/" + pathInfo, out targetPath) == false)
            {
                return NotFound();
            }
            string fileExt = Path.GetExtension(targetPath);
            if (subtitleTracks || (subtitle && track > 0))
            {
                // MKV 內嵌文字字幕：只處理已開放播放的 .mkv
                if (fileExt.Equals(".mkv", StringComparison.OrdinalIgnoreCase) == false ||
                    config.PlayTypes.Contains(fileExt) == false ||
                    System.IO.File.Exists(targetPath) == false)
                {
                    return NotFound();
                }
                if (subtitleTracks)
                {
                    var list = MatroskaSubtitleReader.ListTracks(targetPath)
                        .Where(t => t.IsSupported)
                        .Select(t => new
                        {
                            number = t.Number,
                            name = t.Name,
                            language = t.Language,
                            codec = t.CodecId,
                            isDefault = t.IsDefault,
                            isForced = t.IsForced
                        }).ToList();
                    return new { tracks = list };
                }
                FileInfo mkv = new FileInfo(targetPath);
                string cacheKey = string.Format("mkvsub://{0}|{1}|{2}|{3}", targetPath, mkv.Length, mkv.LastWriteTimeUtc.Ticks, track);
                string cachedVtt = Ioc.GetCache().Get<string>(cacheKey);
                if (cachedVtt == null)
                {
                    try
                    {
                        cachedVtt = MatroskaSubtitleReader.ExtractAsWebVtt(targetPath, track);
                    }
                    catch (Exception ex)
                    {
                        logger.Error(ex, "extract mkv subtitle failed: " + targetPath);
                        return NotFound();
                    }
                    if (cachedVtt == null)
                    {
                        return NotFound();
                    }
                    Ioc.GetCache().Set(cacheKey, cachedVtt, TimeSpan.FromMinutes(30));
                }
                return this.Content(cachedVtt, "text/vtt; charset=utf-8");
            }
            if (subtitle)
            {
                // 字幕不受 playtypes 白名單限制；統一轉成 UTF-8 的 WebVTT 回傳
                if (SubtitleConverter.IsSubtitleExtension(fileExt) == false || System.IO.File.Exists(targetPath) == false)
                {
                    return NotFound();
                }
                if (new FileInfo(targetPath).Length > 2 * 1024 * 1024)
                {
                    return BadRequest("字幕檔過大");
                }
                string vtt = SubtitleConverter.ToWebVtt(System.IO.File.ReadAllBytes(targetPath), fileExt);
                return this.Content(vtt, "text/vtt; charset=utf-8");
            }
            // 影片類型（.avi/.wmv/.rmvb…）瀏覽器播不了，所以不在 playtypes 白名單；但「下載檔案」按鈕要能下載，
            // 否則會拿到下面這段 404 文字，被瀏覽器存成 .txt。只放行「確實存在的影片檔」的下載，其它類型仍照白名單
            bool videoDownload = download && Helper.GetFileDocType(fileExt) == Helper.ConstStrings.Video &&
                                 System.IO.File.Exists(targetPath);
            if (config.PlayTypes.Contains(fileExt) == false && videoDownload == false)
            {
                return this.NotFound(string.Format("{0}　格式不支援{1}目前支援格式為: {2}",
                    fileExt,
                    Environment.NewLine,
                    string.Join(",", config.PlayTypes)));
                //return this.Forbid();
            }
            if (mp3)
            {
                // FLAC 轉好的 MP3 快取（沒轉好就 404，前端會等到狀態變成 ready 才用這個網址）
                string cached = transcodeService.GetReadyFile(targetPath);
                if (cached == null)
                {
                    return NotFound("尚未轉檔完成");
                }
                return this.PhysicalFile(cached, "audio/mpeg", true);
            }
            if (cover)
            {
                try
                {
                    using (TagLib.File tagFile = TagLib.File.Create(targetPath))
                    {
                        TagLib.IPicture pic = tagFile.Tag.Pictures.FirstOrDefault();
                        if (pic != null && pic.Data.Count > 0)
                        {
                            Response.Headers["Cache-Control"] = "private, max-age=86400";
                            return this.File(pic.Data.Data, string.IsNullOrEmpty(pic.MimeType) ? "image/jpeg" : pic.MimeType);
                        }
                    }
                }
                catch
                {
                }
                return NotFound();
            }
            if (preview && (fileExt.Equals(".md", StringComparison.OrdinalIgnoreCase) ||
                            fileExt.Equals(".txt", StringComparison.OrdinalIgnoreCase)))
            {
                string text = TextDecoder.Decode(System.IO.File.ReadAllBytes(targetPath));
                if (fileExt.Equals(".md", StringComparison.OrdinalIgnoreCase))
                {
                    return new { type = "md", html = Markdown.ToHtml(text, TextPreviewMarkdownPipeline) };
                }
                return new { type = "txt", text };
            }
            if (download)
            {
                // 下載：帶檔名（Content-Disposition: attachment），仍開啟 Range，瀏覽器下載中斷後可以續傳
                return this.PhysicalFile(targetPath, MimeTypeMap.GetMimeType(fileExt), Path.GetFileName(targetPath), true);
            }
            return this.PhysicalFile(targetPath, MimeTypeMap.GetMimeType(fileExt), true);
        }

        /// <summary>
        /// 前端偵測到播放卡住/失敗時回報目前狀態（readyState、緩衝、估算速度…），寫進伺服端日誌，
        /// 這樣不用拿著手機看畫面，也能在伺服器的 log 看到手機端的實際情況。
        /// </summary>
        [HttpPost]
        [Route("api/playdiag")]
        [UserAuthorize]
        public dynamic PlayDiag([FromBody] PlayDiagModel model)
        {
            if (model == null)
            {
                return BadRequest();
            }
            string ua = Request.Headers["User-Agent"];
            string ip = HttpContext.Connection.RemoteIpAddress == null ? "?" : HttpContext.Connection.RemoteIpAddress.ToString();
            PlaybackLogMiddleware.PlaybackLogger.Info("clientdiag {0} {1} [{2}] {3} :: {4}",
                ip,
                PlaybackLogMiddleware.DescribeDevice(ua),
                PlaybackLogMiddleware.Shorten(model.evt, 30),
                PlaybackLogMiddleware.Shorten(model.path, 200),
                PlaybackLogMiddleware.Shorten(model.detail, 1500));
            return new { ok = true };
        }

        /// <summary>
        /// 登入會員點 CUE 或它的 FLAC：回傳這張專輯的曲目與拆軌進度（沒轉過就排進佇列）。前端開著專輯視窗時每隔幾秒再呼叫一次取得最新進度。
        /// </summary>
        [HttpPost]
        [Route("api/cue/open")]
        [UserAuthorize]
        public dynamic CueOpen([FromBody] CueOpenModel model)
        {
            // UserAuthorize 只擋 /get/ 開頭的網址，其他 API 要自己檢查登入
            if (User.Identity.IsAuthenticated == false)
            {
                return Unauthorized();
            }
            string path = string.IsNullOrEmpty(model?.id) ? null : fimgr.GetPath(model.id);
            string error;
            CueAlbumResult album = Ioc.Get<IVideoConvertService>().OpenCueAlbum(path, User.Identity.Name, out error);
            if (album == null)
            {
                return new { ok = false, message = error };
            }
            return new { ok = true, album };
        }

        /// <summary>拆軌暫存裡的單曲 MP3（支援 Range）</summary>
        [HttpGet]
        [Route("api/cue/file/{key}/{n:int}")]
        [UserAuthorize]
        public dynamic CueFile(string key, int n)
        {
            if (User.Identity.IsAuthenticated == false)
            {
                return Unauthorized();
            }
            string file = Ioc.Get<IVideoConvertService>().GetCueCacheFile(key, n);
            if (file == null)
            {
                return NotFound();
            }
            return this.PhysicalFile(file, "audio/mpeg", true);
        }

        /// <summary>
        /// 查詢 FLAC 轉 MP3 的狀態（前端在有「轉檔中」的歌曲時每幾秒呼叫一次）；first 是使用者點了還沒轉好的那首，移到佇列最前面。
        /// </summary>
        /// <summary>音量平衡（專輯頁）：傳入專輯內歌曲的 id，回傳離群曲要調整的 dB；還在分析時 pending &gt; 0，前端稍後再問</summary>
        [HttpPost]
        [Route("api/loudness/album")]
        public dynamic AlbumLoudness([FromBody] AlbumLoudnessModel model)
        {
            if (User.Identity.IsAuthenticated == false)
            {
                return Unauthorized();
            }
            if (model == null || model.ids == null)
            {
                return BadRequest();
            }
            Dictionary<string, string> idPaths = new Dictionary<string, string>();
            foreach (string id in model.ids.Take(200))
            {
                string path = string.IsNullOrEmpty(id) ? null : fimgr.GetPath(id);
                if (string.IsNullOrEmpty(path) == false)
                {
                    idPaths[id] = path;
                }
            }
            Dictionary<string, double> gains = loudnessService.GetAlbumGains(idPaths, out int pending, out Dictionary<string, string> notes);
            if (User.IsInRole("Admin") == false)
            {
                notes.Clear();
            }
            return new { gains, pending, notes };
        }

        [HttpPost]
        [Route("api/transcode/status")]
        [UserAuthorize]
        public dynamic TranscodeStatus([FromBody] TranscodeStatusModel model)
        {
            if (model == null || model.ids == null)
            {
                return BadRequest();
            }
            if (string.IsNullOrEmpty(model.first) == false)
            {
                string firstPath = fimgr.GetPath(model.first);
                if (string.IsNullOrEmpty(firstPath) == false)
                {
                    transcodeService.Prioritize(firstPath);
                }
            }
            Dictionary<string, string> states = new Dictionary<string, string>();
            foreach (string id in model.ids.Take(500))
            {
                string path = fimgr.GetPath(id);
                if (string.IsNullOrEmpty(path) == false && transcodeService.IsSource(path))
                {
                    states[id] = transcodeService.GetState(path);
                }
            }
            return new { states };
        }

        /// <summary>
        /// 動畫資料夾裡第一個 MKV 的編碼資訊（影片 H.264 profile／位元深度、H.265、音訊 AC3／DTS…），前端用它加上瀏覽器的 canPlayType 判斷，
        /// 提示「你的瀏覽器可能無法播放」。只讀檔案前段，結果依「路徑＋大小＋修改時間」快取；資料夾裡沒有 MKV 回傳 file = null。
        /// </summary>
        [HttpGet]
        [Route("api/mediainfo")]
        [UserAuthorize]
        public dynamic MediaInfo([FromQuery] string id)
        {
            string folderPath = string.IsNullOrEmpty(id) ? null : fimgr.GetPath(id);
            if (string.IsNullOrEmpty(folderPath) || Directory.Exists(folderPath) == false)
            {
                return NotFound();
            }
            FileInfo mkv = new DirectoryInfo(folderPath).EnumerateFiles("*.mkv")
                .Where(f => f.Attributes.HasFlag(FileAttributes.Hidden) == false)
                .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
            if (mkv == null)
            {
                return new { file = (string)null, video = new object[0], audio = new object[0] };
            }
            string cacheKey = string.Format("mkvinfo://{0}|{1}|{2}", mkv.FullName, mkv.Length, mkv.LastWriteTimeUtc.Ticks);
            MkvMediaInfo info = Ioc.GetCache().Get<MkvMediaInfo>(cacheKey);
            if (info == null)
            {
                info = MkvCodecInspector.Inspect(mkv.FullName);
                Ioc.GetCache().Set(cacheKey, info, TimeSpan.FromHours(6));
            }
            List<ConvertFile> fixFiles = (User.IsInRole("Admin") && CanFixVideo(folderPath))
                ? videoConvertService.GetFixFiles(folderPath) : new List<ConvertFile>();
            return new
            {
                file = mkv.Name,
                video = info.Video.Select(v => new { label = v.Label, mime = v.Mime, always_unsupported = v.AlwaysUnsupported }),
                audio = info.Audio.Select(a => new { label = a.Label, mime = a.Mime, is_default = a.IsDefault }),
                // 管理者才有：資料夾裡不符合最保守播放標準的 MKV（影片不是 H.264 8-bit，或音軌不是 AAC／MP3），前端據此顯示「修正」按鈕
                fix_count = fixFiles.Count,
                fix_enabled = videoConvertService.Enabled,
                fix_plans = fixFiles.Select(f => f.Name + "：" + f.Plan)
            };
        }

        /// <summary>
        /// 標註（或取消）動畫資料夾「無法播放」：只有管理者可以，而且只限可評分的動畫資料夾。這只是提醒，不會擋人點進去試播。
        /// </summary>
        [HttpPost]
        [Route("api/unplayable")]
        [UserAuthorize]
        public dynamic SetUnplayable([FromBody] UnplayableInputModel model)
        {
            if (User.IsInRole("Admin") == false)
            {
                return StatusCode(403);
            }
            if (model == null || string.IsNullOrEmpty(model.id))
            {
                return BadRequest("參數錯誤");
            }
            string folderPath = fimgr.GetPath(model.id);
            if (string.IsNullOrEmpty(folderPath) || Directory.Exists(folderPath) == false)
            {
                return NotFound("找不到這個資料夾");
            }
            if (ratingService.IsRateable(folderPath) == false)
            {
                return BadRequest("這個資料夾不支援標註");
            }
            string key = ratingService.Resolve(new DirectoryInfo(folderPath).Name).Key;
            if (model.value)
            {
                string by = (User.Identity as System.Security.Claims.ClaimsIdentity)?.Label;
                unplayableService.Set(key, string.IsNullOrEmpty(by) ? User.Identity.Name : by);
            }
            else
            {
                unplayableService.Clear(key);
            }
            UnplayableInfo mark = unplayableService.Get(key);
            return new { ok = true, unplayable = mark != null, unplayable_by = mark == null ? null : mark.By, unplayable_time = mark == null ? (long?)null : mark.Time };
        }

        /// <summary>
        /// 管理者看「目前的封面從哪來」（資料夾裡的圖檔，或影片內嵌）；沒有封面檔時 exists 是 false。只限可評分的動畫資料夾。
        /// </summary>
        [HttpGet]
        [Route("api/coverinfo")]
        [UserAuthorize]
        public dynamic CoverInfo([FromQuery] string id)
        {
            if (User.IsInRole("Admin") == false)
            {
                return StatusCode(403);
            }
            string folderPath = string.IsNullOrEmpty(id) ? string.Empty : fimgr.GetPath(id);
            if (string.IsNullOrEmpty(folderPath) || Directory.Exists(folderPath) == false || IsCoverFolder(id, folderPath) == false)
            {
                return NotFound();
            }
            WhatSearch.Services.FolderCover cover = Ioc.Get<IFolderCoverService>().Find(folderPath);
            Response.Headers["Cache-Control"] = "no-store";
            return new { exists = cover != null, source = cover == null ? null : cover.Source };
        }

        /// <summary>
        /// 管理者幫動畫資料夾或專輯頁找封面：動畫用名稱到 AniList、Bangumi、Kitsu 搜尋，專輯用專輯名稱與演出者到 iTunes、MusicBrainz 搜尋，
        /// 回傳候選封面（縮圖與大圖網址）。只限可評分的動畫資料夾與專輯頁。
        /// </summary>
        [HttpGet]
        [Route("api/covercandidates")]
        [UserAuthorize]
        public async Task<IActionResult> CoverCandidates([FromQuery] string id, [FromQuery] string q, [FromQuery] string artist)
        {
            if (User.IsInRole("Admin") == false)
            {
                return StatusCode(403);
            }
            string keyword = (q ?? string.Empty).Trim();
            string artistName = (artist ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(id) || keyword.Length == 0 || keyword.Length > 100 || artistName.Length > 100)
            {
                return BadRequest("參數錯誤");
            }
            string folderPath = fimgr.GetPath(id);
            if (string.IsNullOrEmpty(folderPath) || Directory.Exists(folderPath) == false)
            {
                return NotFound("找不到這個資料夾");
            }
            if (IsCoverFolder(id, folderPath) == false)
            {
                return BadRequest("這個資料夾不支援更換封面");
            }
            try
            {
                // 三種資料夾各走各的來源，互不混用：動畫搜動畫站；電影只搜 TMDB；專輯頁搜音樂來源（專輯名稱＋演出者）
                CoverSearchResult result;
                if (ratingService.IsRateable(folderPath))
                {
                    result = await Ioc.Get<ICoverSearchService>().SearchAsync(keyword);
                }
                else if (ratingService.IsMovieFolder(folderPath))
                {
                    string coverSource = Ioc.GetConfig().Rating.Movies.CoverSource;
                    if (string.Equals(coverSource, "tmdb", StringComparison.OrdinalIgnoreCase) == false)
                    {
                        return BadRequest("這個電影資料夾還沒設定自動找圖（rating.movies.coverSource 要寫 tmdb）；也可以改用貼上圖片或圖片網址");
                    }
                    MovieNameParser.ParseKeyword(keyword, out string movieTitle, out int? movieYear);
                    result = await Ioc.Get<ICoverSearchService>().SearchMovieAsync(movieTitle, movieYear);
                }
                else
                {
                    result = await Ioc.Get<ICoverSearchService>().SearchAlbumAsync(keyword, artistName);
                }
                return Ok(new
                {
                    items = result.Items.Select(t => new { title = t.Title, sub_title = t.SubTitle, year = t.Year, format = t.Format, source = t.Source, thumb = t.Thumb, image = t.Image }),
                    warnings = result.Warnings
                });
            }
            catch (InvalidOperationException ex)
            {
                return StatusCode(502, ex.Message);
            }
        }

        /// <summary>
        /// 管理者把選定的候選封面存成資料夾裡的 cover.jpg（已有就覆蓋；先寫到系統暫存目錄再取代，失敗不會留下半張圖）。
        /// 圖片網址只收各搜尋來源的圖片網域，且內容必須是 JPEG。
        /// </summary>
        [HttpPost]
        [Route("api/coverset")]
        [UserAuthorize]
        public async Task<IActionResult> SetCover([FromBody] CoverSetInputModel model)
        {
            if (User.IsInRole("Admin") == false)
            {
                return StatusCode(403);
            }
            if (model == null || string.IsNullOrEmpty(model.id) || string.IsNullOrEmpty(model.url))
            {
                return BadRequest("參數錯誤");
            }
            string folderPath = fimgr.GetPath(model.id);
            if (string.IsNullOrEmpty(folderPath) || Directory.Exists(folderPath) == false)
            {
                return NotFound("找不到這個資料夾");
            }
            if (IsCoverFolder(model.id, folderPath) == false)
            {
                return BadRequest("這個資料夾不支援更換封面");
            }
            ICoverSearchService coverSearch = Ioc.Get<ICoverSearchService>();
            if (coverSearch.IsAllowedImageUrl(model.url) == false)
            {
                return BadRequest("不支援的圖片來源");
            }
            byte[] data;
            try
            {
                data = await coverSearch.DownloadJpegAsync(model.url);
            }
            catch (InvalidOperationException ex)
            {
                return StatusCode(502, ex.Message);
            }
            return WriteCoverFile(folderPath, data, "候選圖");
        }

        /// <summary>把 JPEG 位元組寫成資料夾裡的 cover.jpg（已有就覆蓋）；先寫到系統暫存目錄再取代，失敗不會留下半張圖</summary>
        IActionResult WriteCoverFile(string folderPath, byte[] data, string how)
        {
            string target = Path.Combine(folderPath, "cover.jpg");
            // 暫存檔放在系統暫存目錄：放在分享資料夾裡，檔案監看器會先看到它再被改名，白白建一筆索引
            string temp = Path.Combine(Path.GetTempPath(), "uni2share-cover-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                System.IO.File.WriteAllBytes(temp, data);
                System.IO.File.Move(temp, target, true);
            }
            catch (Exception ex)
            {
                logger.Error(ex, "寫入 cover.jpg 失敗：" + target);
                try { System.IO.File.Delete(temp); } catch (Exception) { }
                return StatusCode(500, "寫入失敗，請確認資料夾可以寫入");
            }
            logger.Info("更換封面（" + how + "）：" + target + "（" + User.Identity.Name + "）");
            return Ok(new { ok = true });
        }

        /// <summary>自己提供圖片的共用檢查：管理者、資料夾存在、支援換封面。通過回傳 null</summary>
        IActionResult CheckCoverTarget(string id, out string folderPath)
        {
            folderPath = null;
            if (User.IsInRole("Admin") == false)
            {
                return StatusCode(403);
            }
            if (string.IsNullOrEmpty(id))
            {
                return BadRequest("參數錯誤");
            }
            try
            {
                folderPath = fimgr.GetPath(id);
            }
            catch (FormatException)
            {
                // id 不是合法的資料夾編碼
                folderPath = null;
            }
            if (string.IsNullOrEmpty(folderPath) || Directory.Exists(folderPath) == false)
            {
                return NotFound("找不到這個資料夾");
            }
            if (IsCoverFolder(id, folderPath) == false)
            {
                return BadRequest("這個資料夾不支援更換封面");
            }
            return null;
        }

        const long CoverUploadMaxBytes = 20 * 1024 * 1024;

        /// <summary>
        /// 管理者用自己的圖片當封面：手機上「複製圖片」後貼上、選照片，或電腦拖放。伺服器轉成 JPEG（必要時縮小）存成 cover.jpg。
        /// </summary>
        [HttpPost]
        [Route("api/coverupload")]
        [UserAuthorize]
        [RequestSizeLimit(22 * 1024 * 1024)]
        public async Task<IActionResult> UploadCover([FromForm] string id, [FromForm] Microsoft.AspNetCore.Http.IFormFile file)
        {
            IActionResult error = CheckCoverTarget(id, out string folderPath);
            if (error != null)
            {
                return error;
            }
            if (file == null || file.Length == 0)
            {
                return BadRequest("沒有收到圖片");
            }
            if (file.Length > CoverUploadMaxBytes)
            {
                return BadRequest("圖片太大（上限 20 MB）");
            }
            byte[] raw;
            using (MemoryStream ms = new MemoryStream())
            {
                await file.CopyToAsync(ms);
                raw = ms.ToArray();
            }
            return await SaveCoverFromRawAsync(folderPath, raw, "上傳圖片");
        }

        /// <summary>
        /// 管理者貼上圖片網址當封面：伺服器去該網址下載（Google 網域只收圖片主機、不連內網位址），轉成 JPEG 存成 cover.jpg。
        /// </summary>
        [HttpPost]
        [Route("api/coverurl")]
        [UserAuthorize]
        public async Task<IActionResult> SetCoverFromUrl([FromBody] CoverSetInputModel model)
        {
            IActionResult error = CheckCoverTarget(model?.id, out string folderPath);
            if (error != null)
            {
                return error;
            }
            ICoverImportService import = Ioc.Get<ICoverImportService>();
            byte[] raw;
            try
            {
                raw = await import.DownloadAsync(model.url);
            }
            catch (InvalidOperationException ex)
            {
                return StatusCode(502, ex.Message);
            }
            return await SaveCoverFromRawAsync(folderPath, raw, "圖片網址");
        }

        async Task<IActionResult> SaveCoverFromRawAsync(string folderPath, byte[] raw, string how)
        {
            byte[] jpeg;
            try
            {
                jpeg = await Ioc.Get<ICoverImportService>().ToJpegAsync(raw);
            }
            catch (InvalidOperationException ex)
            {
                return BadRequest(ex.Message);
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "處理封面圖片失敗");
                return BadRequest("圖片處理失敗，請換一張圖試試");
            }
            return WriteCoverFile(folderPath, jpeg, how);
        }

        /// <summary>管理者一鍵修正：把這個動畫資料夾裡不符合最保守播放標準的 MKV 全部排進轉檔佇列（影片已經相容就只轉音訊）；做完會留一則站內訊息</summary>
        [HttpPost]
        [Route("api/convertfix")]
        [UserAuthorize]
        public dynamic ConvertFix([FromBody] ConvertFixInputModel model)
        {
            if (User.IsInRole("Admin") == false)
            {
                return StatusCode(403);
            }
            if (model == null || string.IsNullOrEmpty(model.id))
            {
                return BadRequest("參數錯誤");
            }
            string folderPath = fimgr.GetPath(model.id);
            if (string.IsNullOrEmpty(folderPath) || Directory.Exists(folderPath) == false)
            {
                return NotFound("找不到這個資料夾");
            }
            if (CanFixVideo(folderPath) == false)
            {
                return BadRequest("只能修正動畫或電影資料夾裡的 MKV");
            }
            string by = (User.Identity as System.Security.Claims.ClaimsIdentity)?.Label;
            string error;
            AudioChoice choice = null;
            if (string.IsNullOrWhiteSpace(model.lang) == false)
            {
                string lang = VideoConvertService.NormLang(model.lang);
                if (lang.Length > 8)
                {
                    return BadRequest("參數錯誤");
                }
                choice = new AudioChoice { Lang = lang, KeepOthers = model.keepOthers != false };
            }
            List<ConvertJob> queued = videoConvertService.EnqueueFolder(folderPath, string.IsNullOrEmpty(by) ? User.Identity.Name : by, choice, out error);
            if (queued.Count == 0)
            {
                return BadRequest(error ?? "沒有排入任何檔案");
            }
            logger.Info("MKV 修正：{0} 把 {1} 的 {2} 個檔案排進轉檔{3}", User.Identity.Name, new DirectoryInfo(folderPath).Name, queued.Count,
                choice == null ? string.Empty : "（預設音軌 " + choice.Lang + (choice.KeepOthers ? "" : "，其他音軌不保留") + "）");
            return new { queued = queued.Count };
        }

        /// <summary>可以用「修正」轉檔的資料夾：動畫（可評分）或電影</summary>
        bool CanFixVideo(string folderPath)
        {
            return ratingService.IsRateable(folderPath) || ratingService.IsMovieFolder(folderPath);
        }

        public class ConvertFixInputModel
        {
            public string id { get; set; }
            /// <summary>預設播放的音軌語言（jpn、eng…）；沒帶就維持原本的音軌順序</summary>
            public string lang { get; set; }
            /// <summary>其他音軌要不要保留；沒帶當作保留</summary>
            public bool? keepOthers { get; set; }
        }

        /// <summary>管理者按「修正」前先看：這個動畫資料夾需要修正的 MKV 各有哪些音軌，以及可選的預設語言</summary>
        [HttpGet]
        [Route("api/convertfix/audio")]
        [UserAuthorize]
        public dynamic ConvertFixAudio([FromQuery] string id)
        {
            if (User.IsInRole("Admin") == false)
            {
                return StatusCode(403);
            }
            string folderPath = SafeGetPath(id);
            if (string.IsNullOrEmpty(folderPath) || Directory.Exists(folderPath) == false)
            {
                return NotFound("找不到這個資料夾");
            }
            if (CanFixVideo(folderPath) == false)
            {
                return BadRequest("只能修正動畫或電影資料夾裡的 MKV");
            }
            FolderAudioInfo info = videoConvertService.GetFolderAudio(folderPath);
            return new
            {
                needs_choice = info.NeedsChoice,
                languages = info.Languages.Select(l => new { lang = l.Lang, text = l.Text, files = l.Files }),
                total = info.Files.Count,
                files = info.Files.Select(f => new
                {
                    name = f.Name,
                    tracks = f.Tracks.Select(t => new { lang = t.Lang, lang_text = t.LangText, name = t.Name, label = t.Label, is_default = t.IsDefault })
                })
            };
        }

        // ----- 關聯推薦（跨季作品）：管理者設定，所有登入的人能看 -----
        /// <summary>關聯作品清單；rating 是目前使用者自己的評分（沒評分為 null）</summary>
        IEnumerable<object> RelatedItems(IEnumerable<RelatedWork> works)
        {
            string me = RatingViewer();
            return works.Select(w => (object)new { key = w.Key, title = w.Title, id = w.FolderId, where = w.Where, rating = ratingService.Resolve(w.Title, me).Rating }).ToList();
        }

        object RelatedResult(string folderName, List<RelatedWork> related)
        {
            return new
            {
                name = ratingService.Resolve(folderName).Plain,
                can_edit = User.IsInRole("Admin"),
                items = RelatedItems(related)
            };
        }

        /// <summary>這個動畫資料夾的關聯作品（同組的其他作品）</summary>
        [HttpGet]
        [Route("api/related")]
        [UserAuthorize]
        public dynamic GetRelated([FromQuery] string id)
        {
            string folderPath = string.IsNullOrEmpty(id) ? string.Empty : fimgr.GetPath(id);
            if (string.IsNullOrEmpty(folderPath) || Directory.Exists(folderPath) == false || ratingService.IsRateable(folderPath) == false)
            {
                return NotFound();
            }
            string name = new DirectoryInfo(folderPath).Name;
            return RelatedResult(name, relatedService.GetRelated(name));
        }

        /// <summary>管理者搜尋要加入關聯的動畫（名稱包含關鍵字，多個關鍵字用空白分隔）</summary>
        [HttpGet]
        [Route("api/related/search")]
        [UserAuthorize]
        public dynamic SearchRelated([FromQuery] string id, [FromQuery] string q)
        {
            if (User.IsInRole("Admin") == false)
            {
                return StatusCode(403);
            }
            string keyword = (q ?? string.Empty).Trim();
            string folderPath = string.IsNullOrEmpty(id) ? string.Empty : fimgr.GetPath(id);
            if (keyword.Length == 0 || keyword.Length > 100)
            {
                return BadRequest("參數錯誤");
            }
            if (string.IsNullOrEmpty(folderPath) || Directory.Exists(folderPath) == false || ratingService.IsRateable(folderPath) == false)
            {
                return NotFound();
            }
            var found = relatedService.Search(keyword, new DirectoryInfo(folderPath).Name, 30);
            return new { items = RelatedItems(found) };
        }

        /// <summary>管理者設定關聯：keys 是要留在同組的其他作品；沒列出的現有成員會被移出，新的會連同它原本的整組一起併入</summary>
        [HttpPost]
        [Route("api/related")]
        [UserAuthorize]
        public dynamic SetRelated([FromBody] RelatedInputModel model)
        {
            if (User.IsInRole("Admin") == false)
            {
                return StatusCode(403);
            }
            if (model == null || string.IsNullOrEmpty(model.id) || (model.keys != null && model.keys.Count > 200))
            {
                return BadRequest("參數錯誤");
            }
            string folderPath = fimgr.GetPath(model.id);
            if (string.IsNullOrEmpty(folderPath) || Directory.Exists(folderPath) == false || ratingService.IsRateable(folderPath) == false)
            {
                return NotFound("找不到這個資料夾");
            }
            string name = new DirectoryInfo(folderPath).Name;
            try
            {
                var result = relatedService.Apply(name, model.keys);
                logger.Info("關聯推薦：{0} 設定 {1} 的關聯，現在共 {2} 個其他作品", User.Identity.Name, name, result.Count);
                return RelatedResult(name, result);
            }
            catch (Exception ex)
            {
                logger.Error(ex, "儲存關聯推薦失敗");
                return StatusCode(500, "儲存失敗，請稍後再試");
            }
        }

        public class RelatedInputModel
        {
            public string id { get; set; }
            public List<string> keys { get; set; }
        }

        /// <summary>
        /// 讀評分時要用誰的：一般會員是自己；AI 代理人是搭配的會員（沒搭配就當成沒有個人評分）；沒登入是 null
        /// </summary>
        string RatingViewer()
        {
            if (User.Identity.IsAuthenticated == false)
            {
                return null;
            }
            if (User.IsInRole(UserService.AgentRole) == false)
            {
                return User.Identity.Name;
            }
            return Ioc.Get<IUserService>().GetMember(User.Identity.Name)?.OwnerName;
        }

        /// <summary>設定動畫的評分（2.5～5、0.5 為一級，0 = 未評分）；id 是資料夾 id，需登入，且該資料夾必須是可評分的</summary>
        [HttpPost]
        [Route("api/rating")]
        public dynamic SetRating([FromBody] RatingInputModel model)
        {
            if (User.Identity.IsAuthenticated == false)
            {
                return Unauthorized();
            }
            if (User.IsInRole(UserService.AgentRole))
            {
                return StatusCode(403, "AI 代理人只能讀取評分");
            }
            // 0 = 未評分；其餘只收 2.5～5（2 星以下的作品直接刪掉，不評分），以 0.5 為一級
            if (model == null || string.IsNullOrEmpty(model.id) || model.rating < 0 || model.rating > 5 ||
                (model.rating > 0 && model.rating < 2.5) ||
                Math.Abs(model.rating * 2 - Math.Round(model.rating * 2)) > 1e-9)
            {
                return BadRequest("參數錯誤");
            }
            string folderPath = fimgr.GetPath(model.id);
            if (string.IsNullOrEmpty(folderPath) || Directory.Exists(folderPath) == false)
            {
                return NotFound("找不到這個資料夾");
            }
            RatingInfo info;
            if (ratingService.IsMovieFolder(folderPath))
            {
                info = ratingService.ResolveMovie(new DirectoryInfo(folderPath).Name, User.Identity.Name);
            }
            else if (ratingService.IsRateable(folderPath))
            {
                info = ratingService.Resolve(new DirectoryInfo(folderPath).Name);
            }
            else if (IsAlbumFolder(model.id, folderPath))
            {
                info = ratingService.ResolveAlbum(new DirectoryInfo(folderPath).Name, User.Identity.Name);
            }
            else
            {
                return BadRequest("這個資料夾不支援評分");
            }
            ratingService.Set(info.Key, model.rating, User.Identity.Name);
            return new { ok = true, rating = model.rating };
        }

        /// <summary>設定自己對這部動畫的一句話短評（空白 = 刪除）；只有自己看得到，需登入，且該資料夾必須是可評分的動畫</summary>
        [HttpPost]
        [Route("api/ratingnote")]
        public dynamic SetRatingNote([FromBody] RatingNoteInputModel model)
        {
            if (User.Identity.IsAuthenticated == false)
            {
                return Unauthorized();
            }
            if (model == null || string.IsNullOrEmpty(model.id))
            {
                return BadRequest("參數錯誤");
            }
            string folderPath = fimgr.GetPath(model.id);
            if (string.IsNullOrEmpty(folderPath) || Directory.Exists(folderPath) == false)
            {
                return NotFound("找不到這個資料夾");
            }
            bool movieNote = ratingService.IsMovieFolder(folderPath);
            if (movieNote == false && ratingService.IsRateable(folderPath) == false)
            {
                return BadRequest("這個資料夾不支援短評");
            }
            string noteName = new DirectoryInfo(folderPath).Name;
            RatingInfo info = movieNote ? ratingService.ResolveMovie(noteName, User.Identity.Name) : ratingService.Resolve(noteName);
            ratingService.SetNote(info.Key, model.note, User.Identity.Name);
            return new { ok = true, note = ratingService.GetNote(info.Key, User.Identity.Name) };
        }

        /// <summary>目前會員的最愛 id（前端用來標示愛心；不解析檔案，很便宜）</summary>
        [HttpGet]
        [Route("api/favorites")]
        public dynamic GetFavorites()
        {
            if (User.Identity.IsAuthenticated == false)
            {
                return Unauthorized();
            }
            FavoriteData data = favoriteService.Get(User.Identity.Name);
            return new { albums = data.Albums, tracks = data.Tracks };
        }

        /// <summary>目前會員置頂的資料夾 id（前端用來標示圖釘與排序；不解析檔案，很便宜）</summary>
        [HttpGet]
        [Route("api/pins")]
        public dynamic GetPins()
        {
            if (User.Identity.IsAuthenticated == false)
            {
                return Unauthorized();
            }
            return new { ids = Ioc.Get<IPinService>().Get(User.Identity.Name), max = PinService.MaxPins };
        }

        /// <summary>置頂／取消置頂資料夾（每人上限 PinService.MaxPins 個）</summary>
        [HttpPost]
        [Route("api/pin")]
        public dynamic SetPin([FromBody] PinInputModel model)
        {
            if (User.Identity.IsAuthenticated == false)
            {
                return Unauthorized();
            }
            if (model == null || string.IsNullOrEmpty(model.id))
            {
                return BadRequest("參數錯誤");
            }
            // 只接受存在的資料夾；取消置頂不檢查，資料夾被改名或刪除後也要能取消
            if (model.pin && mainService.GetFolderView(model.id) == null)
            {
                return NotFound("找不到這個資料夾");
            }
            string error;
            if (Ioc.Get<IPinService>().Set(User.Identity.Name, model.id, model.pin, out error) == false)
            {
                return new { ok = false, message = error };
            }
            return new { ok = true };
        }

        /// <summary>記下這位會員在某個資料夾選的排序方式</summary>
        [HttpPost]
        [Route("api/sortpref")]
        public dynamic SetSortPref([FromBody] SortPrefInputModel model)
        {
            if (User.Identity.IsAuthenticated == false)
            {
                return Unauthorized();
            }
            if (model == null || Ioc.Get<ISortPrefService>().Set(User.Identity.Name, model.folder, model.sort) == false)
            {
                return BadRequest("參數錯誤");
            }
            return new { ok = true };
        }

        /// <summary>把瀏覽器原本記的排序匯入帳號：只補伺服器沒有的資料夾</summary>
        [HttpPost]
        [Route("api/sortprefs/import")]
        public dynamic ImportSortPrefs([FromBody] SortPrefImportModel model)
        {
            if (User.Identity.IsAuthenticated == false)
            {
                return Unauthorized();
            }
            if (model == null || model.items == null)
            {
                return BadRequest("參數錯誤");
            }
            return new { sorts = Ioc.Get<ISortPrefService>().Import(User.Identity.Name, model.items) };
        }

        /// <summary>加入/移除最愛。kind: album（資料夾 id）或 track（音樂檔 id）</summary>
        [HttpPost]
        [Route("api/favorites")]
        public dynamic SetFavorite([FromBody] FavoriteInputModel model)
        {
            if (User.Identity.IsAuthenticated == false)
            {
                return Unauthorized();
            }
            if (model == null || string.IsNullOrEmpty(model.id) ||
                (model.kind != FavoriteService.KindAlbum && model.kind != FavoriteService.KindTrack))
            {
                return BadRequest("參數錯誤");
            }
            if (model.fav)
            {
                // 只接受存在的資料夾/音樂檔，避免塞進任意字串
                bool ok = model.kind == FavoriteService.KindAlbum
                    ? mainService.GetFolderView(model.id) != null
                    : mainService.GetMusicFileView(model.id) != null;
                if (ok == false)
                {
                    return NotFound("找不到這個項目");
                }
            }
            favoriteService.Set(User.Identity.Name, model.kind, model.id, model.fav);
            if (model.fav && model.kind == FavoriteService.KindTrack)
            {
                // 收藏單曲時就先在背景分析響度，進「我的最愛」時通常已經算好
                loudnessService.Enqueue(fimgr.GetPath(model.id));
            }
            return new { ok = true };
        }

        /// <summary>
        /// 回報「聽過一首」（前端實際聽滿 30 秒或過半才呼叫，一次播放只報一次）。只記登入會員，寫進 plays.jsonl 供長期統計。
        /// </summary>
        [HttpPost]
        [Route("api/plays")]
        public dynamic RecordPlay([FromBody] PlayInputModel model)
        {
            if (User.Identity.IsAuthenticated == false)
            {
                return Unauthorized();
            }
            if (model == null || playStatService.Record(User.Identity.Name, model.id, model.title, model.artist, model.album, model.duration) == false)
            {
                return BadRequest("參數錯誤");
            }
            return new { ok = true };
        }

        /// <summary>目前會員的聽歌統計。days：最近幾天（7／30／365），0 或沒帶是全部</summary>
        [HttpGet]
        [Route("api/plays/stats")]
        public dynamic GetPlayStats([FromQuery] int days = 0)
        {
            if (User.Identity.IsAuthenticated == false)
            {
                return Unauthorized();
            }
            if (days < 0 || days > 3650)
            {
                days = 0;
            }
            PlayStatsResult stats = playStatService.GetStats(User.Identity.Name, days);
            MarkMissingPlays(stats);
            return stats;
        }

        // ----- 最近看過（影片／動畫）：每位會員一份，以作品為單位 -----
        static readonly HashSet<string> WatchedVideoExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".mp4", ".m4v", ".mkv", ".webm", ".mov", ".avi", ".wmv" };

        string SafeGetPath(string id)
        {
            try { return string.IsNullOrEmpty(id) ? null : fimgr.GetPath(id); } catch (Exception) { return null; }
        }

        /// <summary>回報看到哪裡（前端看超過 30 秒、或看完才呼叫）。只記登入會員</summary>
        [HttpPost]
        [Route("api/watched")]
        public dynamic RecordWatched([FromBody] WatchedInputModel model)
        {
            if (User.Identity.IsAuthenticated == false)
            {
                return Unauthorized();
            }
            string filePath = model == null ? null : SafeGetPath(model.id);
            if (string.IsNullOrEmpty(filePath) || System.IO.File.Exists(filePath) == false || WatchedVideoExts.Contains(Path.GetExtension(filePath)) == false
                || double.IsNaN(model.d) || double.IsNaN(model.t) || model.d <= 0 || model.d > 86400 * 2 || model.t < 0 || (model.ended == false && model.t < 30))
            {
                return BadRequest("參數錯誤");
            }
            DirectoryInfo dir = new FileInfo(filePath).Directory;
            string key = model.id, work = Path.GetFileNameWithoutExtension(filePath);
            if (dir != null && ratingService.IsRateable(dir.FullName))
            {
                // 動畫資料夾：同一部的各集合成一筆
                key = fimgr.GetIdByFilePath(dir.FullName);
                work = ratingService.Resolve(dir.Name).Plain;
            }
            bool done = model.ended || model.t / model.d >= 0.9;
            watchedService.Record(User.Identity.Name, new WatchedEntry
            {
                Key = key,
                FileId = fimgr.GetIdByFilePath(filePath),   // 統一成清單上用的 id 寫法（同一個檔案不論前端怎麼編碼都對得上）
                Work = work,
                Title = Path.GetFileName(filePath),
                Seconds = model.ended ? 0 : (int)Math.Min(model.t, model.d),
                Duration = (int)model.d,
                Done = done ? 1 : 0
            });
            return new { ok = true };
        }

        /// <summary>目前會員的最近看過，最新的在前；missing 表示那支影片已經不存在</summary>
        [HttpGet]
        [Route("api/watched")]
        public dynamic GetWatched()
        {
            if (User.Identity.IsAuthenticated == false)
            {
                return Unauthorized();
            }
            var list = watchedService.Get(User.Identity.Name);
            var items = new List<object>();
            bool anyExists = false;
            var rows = new List<(WatchedEntry e, string filePath, string folderId)>();
            foreach (WatchedEntry e in list)
            {
                string filePath = SafeGetPath(e.FileId);
                bool exists = string.IsNullOrEmpty(filePath) == false && System.IO.File.Exists(filePath);
                anyExists |= exists;
                string folderId = null;
                if (exists)
                {
                    DirectoryInfo dir = new FileInfo(filePath).Directory;
                    folderId = dir == null ? null : fimgr.GetIdByFilePath(dir.FullName);
                }
                rows.Add((e, filePath, folderId));
            }
            foreach (var r in rows)
            {
                // 全部都找不到時多半是分享磁碟沒連上，不標「已不存在」以免誤導
                bool missing = anyExists && r.folderId == null;
                items.Add(new
                {
                    key = r.e.Key,
                    id = r.e.FileId,
                    work = r.e.Work,
                    title = r.e.Title,
                    folderId = r.folderId,
                    t = r.e.Seconds,
                    d = r.e.Duration,
                    w = r.e.Done,
                    time = r.e.Time.ToString("yyyy-MM-ddTHH:mm:ss"),
                    missing = missing
                });
            }
            return new { items = items };
        }

        /// <summary>從最近看過移除一部作品</summary>
        [HttpPost]
        [Route("api/watched/remove")]
        public dynamic RemoveWatched([FromBody] WatchedRemoveModel model)
        {
            if (User.Identity.IsAuthenticated == false)
            {
                return Unauthorized();
            }
            if (model == null || string.IsNullOrEmpty(model.key))
            {
                return BadRequest("參數錯誤");
            }
            return new { removed = watchedService.Remove(User.Identity.Name, model.key) };
        }

        /// <summary>記一筆最近搜尋（前端按 Enter、或搜尋後點了結果才呼叫）。只記登入會員，每位最多 10 筆</summary>
        [HttpPost]
        [Route("api/searches")]
        public dynamic RecordSearch([FromBody] RecentSearchInputModel model)
        {
            if (User.Identity.IsAuthenticated == false)
            {
                return Unauthorized();
            }
            if (model == null || recentSearchService.Normalize(model.q) == null)
            {
                return BadRequest("參數錯誤");
            }
            recentSearchService.Record(User.Identity.Name, model.q);
            return new { ok = true };
        }

        /// <summary>目前會員的最近搜尋，最新的在前</summary>
        [HttpGet]
        [Route("api/searches")]
        public dynamic GetSearches()
        {
            if (User.Identity.IsAuthenticated == false)
            {
                return Unauthorized();
            }
            return new { items = recentSearchService.Get(User.Identity.Name).Select(e => new { q = e.Query, time = e.Time.ToString("yyyy-MM-ddTHH:mm:ss") }).ToList() };
        }

        /// <summary>移除一筆最近搜尋；q 留空表示全部清除</summary>
        [HttpPost]
        [Route("api/searches/remove")]
        public dynamic RemoveSearch([FromBody] RecentSearchInputModel model)
        {
            if (User.Identity.IsAuthenticated == false)
            {
                return Unauthorized();
            }
            if (model == null || string.IsNullOrWhiteSpace(model.q))
            {
                recentSearchService.Clear(User.Identity.Name);
                return new { removed = true };
            }
            return new { removed = recentSearchService.Remove(User.Identity.Name, model.q) };
        }

        /// <summary>記下登入會員最後瀏覽的資料夾（後台會員列表的「最近看過」用）；失敗不影響瀏覽</summary>
        void RecordFolderActivity(string folderId)
        {
            if (User.Identity.IsAuthenticated == false)
            {
                return;
            }
            try
            {
                activityService.SetFolder(User.Identity.Name, Helper.DecodeUrlBase64(folderId).Replace('\\', '/'));
            }
            catch (Exception)
            {
            }
        }

        /// <summary>
        /// 把統計裡「檔案／資料夾已經不存在」的標上 missing（只標示，紀錄不動）。
        /// 只檢查畫面會列出的那幾十列，每種檔案路徑只查一次。
        /// 一般（非 CUE）曲目全部都找不到時不標：多半是分享磁碟沒連上，標了會誤導。
        /// </summary>
        void MarkMissingPlays(PlayStatsResult stats)
        {
            var fileExists = new Dictionary<string, bool>(StringComparer.Ordinal);
            Func<string, bool> trackExists = id =>
            {
                bool ok;
                if (fileExists.TryGetValue(id, out ok) == false)
                {
                    string path = null;
                    try { path = fimgr.GetPath(id); } catch (Exception) { }
                    ok = string.IsNullOrEmpty(path) == false && System.IO.File.Exists(path);
                    fileExists[id] = ok;
                }
                return ok;
            };
            var tracks = stats.TopTracks.Concat(stats.Recent).Where(t => t.FolderId != null).ToList();
            if (tracks.Count == 0 || tracks.All(t => trackExists(t.Id) == false))
            {
                return;
            }
            foreach (PlayStatTrack t in tracks)
            {
                t.Missing = trackExists(t.Id) == false;
            }
            foreach (PlayStatAlbum a in stats.TopAlbums.Where(x => x.FolderId != null))
            {
                string path = null;
                try { path = fimgr.GetPath(a.FolderId); } catch (Exception) { }
                a.Missing = string.IsNullOrEmpty(path) || System.IO.Directory.Exists(path) == false;
            }
        }

        /// <summary>自訂「我的最愛」單曲的順序（拖曳排序後呼叫）。ids 是畫面上單曲由上到下的 id；沒列在 ids 裡的最愛（例如找不到的）位置不動</summary>
        [HttpPost]
        [Route("api/favorites/reorder")]
        public dynamic ReorderFavorites([FromBody] FavoriteReorderInputModel model)
        {
            if (User.Identity.IsAuthenticated == false)
            {
                return Unauthorized();
            }
            if (model == null || model.ids == null || model.ids.Count == 0 || model.ids.Count > 5000)
            {
                return BadRequest("參數錯誤");
            }
            favoriteService.ReorderTracks(User.Identity.Name, model.ids);
            return new { ok = true };
        }

        /// <summary>
        /// 「我的最愛」清單：先列專輯（最近加入的在前），再列歌曲（依加入順序，等於一份虛擬精選歌單）。
        /// 已被改名/刪除而找不到的項目不列出（資料保留，檔案回來就會再出現），只在訊息裡提示筆數。
        /// </summary>
        [HttpGet]
        [Route("api/favorites/items")]
        public dynamic GetFavoriteItems()
        {
            if (User.Identity.IsAuthenticated == false)
            {
                return Unauthorized();
            }
            FavoriteData data = favoriteService.Get(User.Identity.Name);
            List<FileInfoView> items = new List<FileInfoView>();
            int missing = 0;
            List<string> missingNames = new List<string>();
            foreach (string id in Enumerable.Reverse(data.Albums))
            {
                FileInfoView view = mainService.GetFolderView(id);
                if (view == null) { missing++; missingNames.Add(FavoriteNameOf(id)); } else { items.Add(view); }
            }
            int pending = 0;
            foreach (string id in data.Tracks)
            {
                FileInfoView view = mainService.GetMusicFileView(id);
                if (view == null)
                {
                    missing++;
                    missingNames.Add(FavoriteNameOf(id));
                    continue;
                }
                string trackPath = fimgr.GetPath(id);
                if (loudnessService.Apply(view, trackPath))
                {
                    pending++;
                }
                if (User.IsInRole("Admin") == false)
                {
                    view.LoudnessNote = null;
                }
                if (transcodeService.IsSource(trackPath))
                {
                    view.TranscodeState = transcodeService.GetState(trackPath);
                }
                items.Add(view);
            }
            string message = "我的最愛 " + items.Count + " 筆.";
            if (missing > 0)
            {
                message += "（另有 " + missing + " 筆找不到，可能已改名或刪除）";
            }
            // pending：還在背景分析響度的單曲數；前端據此定時更新。target：目標響度（LUFS）
            return new { message, items, pending, target = loudnessService.TargetLufs, missing, missingNames = missingNames.Take(10).ToList() };
        }

        /// <summary>愛心的 id 是相對路徑的 Base64，解回來取最後一段當名稱（給「清除找不到的」確認視窗顯示）；解不開就原樣回傳</summary>
        static string FavoriteNameOf(string id)
        {
            try
            {
                string rel = Helper.DecodeUrlBase64(id).Replace('\\', '/').TrimEnd('/');
                int i = rel.LastIndexOf('/');
                return i >= 0 ? rel.Substring(i + 1) : rel;
            }
            catch (Exception)
            {
                return id;
            }
        }

        /// <summary>
        /// 清除自己「我的最愛」裡找不到的項目（資料夾已改名或刪除）。以伺服器現在查到的為準，不信任前端傳來的清單。
        /// 全部都找不到時不清：分享磁碟沒連上時所有項目都會被當成找不到，一鍵清掉會把整份最愛清空。
        /// </summary>
        [HttpPost]
        [Route("api/favorites/prune")]
        public dynamic PruneFavorites()
        {
            if (User.Identity.IsAuthenticated == false)
            {
                return Unauthorized();
            }
            string member = User.Identity.Name;
            FavoriteData data = favoriteService.Get(member);
            List<string> missingAlbums = data.Albums.Where(id => mainService.GetFolderView(id) == null).ToList();
            List<string> missingTracks = data.Tracks.Where(id => mainService.GetMusicFileView(id) == null).ToList();
            int missing = missingAlbums.Count + missingTracks.Count;
            if (missing == 0)
            {
                return new { ok = true, removed = 0, message = "沒有找不到的項目" };
            }
            if (missing == data.Albums.Count + data.Tracks.Count)
            {
                return new { ok = false, removed = 0, message = "你的最愛全部都找不到，可能是分享的磁碟沒連上，先不清除，請稍後再試" };
            }
            int removed = favoriteService.RemoveItems(member, missingAlbums, missingTracks);
            logger.Info("{0} 清除找不到的最愛 {1} 筆", member, removed);
            return new { ok = true, removed, message = "已清除 " + removed + " 筆找不到的項目" };
        }

        [Route("api/info")]
        public dynamic Info()
        {
            return new
            {
                Name = User.Identity.Name,
                Ip = WebHelper.GetClientIp(),
                Host = Environment.MachineName,
                // 是否啟用 FLAC 轉 MP3（前端據此顯示轉檔狀態與「播原檔」選項）
                Transcode = transcodeService.Enabled,
                // 是否為管理者（前端據此顯示「無法播放」註記按鈕）
                Admin = User.Identity.IsAuthenticated && User.IsInRole("Admin"),
                // 管理者還沒看的異常請求事件數（非管理者一律 0）
                // 加上管理者訊息（轉檔完成等）的未讀數
                Alerts = (User.Identity.IsAuthenticated && User.IsInRole("Admin")) ? abnormalService.GetUnread() + Ioc.Get<IAdminMessageService>().GetUnread() : 0,
                // 新上架的未讀數；沒登入或沒有啟用新上架為 null（前端據此決定要不要顯示入口）
                News = (newsService.Enabled && User.Identity.IsAuthenticated) ? (int?)newsService.GetUnread(User.Identity.Name) : null
            };
        }

        /// <summary>
        /// 新上架清單（新到舊，最近 100 筆）。不會標示已讀；unread 是這個會員「上次看之後」才出現的。
        /// folderId 是動畫/專輯資料夾的 id，前端用它直接進入該資料夾。
        /// </summary>
        [HttpGet]
        [Route("api/news")]
        public dynamic GetNews()
        {
            if (User.Identity.IsAuthenticated == false)
            {
                return Unauthorized();
            }
            if (newsService.Enabled == false)
            {
                return new { enabled = false, items = new object[0], unread = 0 };
            }
            long last = newsService.GetLastRead(User.Identity.Name);
            var items = newsService.GetEvents(300).Select(e => new
            {
                id = e.Id,
                share = e.Share,
                kind = e.Kind,
                title = e.Title,
                count = e.Count,
                time = e.Time,
                folderId = fimgr.GetId(e.Path),
                unread = e.Time > last
            }).ToList();
            return new { enabled = true, items, unread = items.Count(t => t.unread) };
        }

        /// <summary>把「新上架」標示成已讀（打開新上架頁時呼叫）</summary>
        [HttpPost]
        [Route("api/news/read")]
        public dynamic ReadNews()
        {
            if (User.Identity.IsAuthenticated == false)
            {
                return Unauthorized();
            }
            newsService.MarkRead(User.Identity.Name);
            return new { ok = true };
        }


        #region input models

        public class PathIdInputModel
        {
            public string pathname { get; set; }
        }

        public class FolderInputModel
        {
            public string p { get; set; }
        }

        public class SearchModel
        {
            public string q { get; set; }
        }

        public class RatingInputModel
        {
            public string id { get; set; }
            public double rating { get; set; }
        }

        public class RatingNoteInputModel
        {
            public string id { get; set; }
            public string note { get; set; }
        }

        public class SortPrefInputModel
        {
            public string folder { get; set; }
            public string sort { get; set; }
        }

        public class SortPrefImportModel
        {
            public Dictionary<string, string> items { get; set; }
        }

        public class PinInputModel
        {
            public string id { get; set; }
            public bool pin { get; set; }
        }

        public class WatchedInputModel
        {
            public string id { get; set; }
            public double t { get; set; }
            public double d { get; set; }
            public bool ended { get; set; }
        }

        public class RecentSearchInputModel
        {
            public string q { get; set; }
        }

        public class WatchedRemoveModel
        {
            public string key { get; set; }
        }

        public class PlayInputModel
        {
            public string id { get; set; }
            public string title { get; set; }
            public string artist { get; set; }
            public string album { get; set; }
            public double duration { get; set; }
        }

        public class FavoriteReorderInputModel
        {
            public List<string> ids { get; set; }
        }

        public class FavoriteInputModel
        {
            public string kind { get; set; }
            public string id { get; set; }
            public bool fav { get; set; }
        }

        // 專輯頁：位在啟用專輯評分的分享根底下，而且資料夾裡有 2 首以上音樂（或是多片裝的母資料夾）
        /// <summary>可以搜尋／更換封面的資料夾：動畫（可評分）、電影資料夾或專輯頁</summary>
        bool IsCoverFolder(string folderId, string folderPath)
        {
            return ratingService.IsRateable(folderPath) || ratingService.IsMovieFolder(folderPath) || IsAlbumFolder(folderId, folderPath);
        }

        bool IsAlbumFolder(string folderId, string folderPath)
        {
            if (ratingService.IsAlbumShare(folderPath) == false || Directory.Exists(folderPath) == false)
            {
                return false;
            }
            int music = new DirectoryInfo(folderPath).EnumerateFiles()
                .Count(f => f.Attributes.HasFlag(FileAttributes.Hidden) == false && Helper.GetFileDocType(f.Extension) == Helper.ConstStrings.Music);
            return music >= 2 || mainService.GetMultiDiscGroups(folderId) != null;
        }

        // ----- 專輯介紹：專輯資料夾裡的 README.md（只有管理者能編輯，會員只能看） -----
        const int AlbumNoteMaxBytes = 64 * 1024;
        const long AlbumNoteReadMaxBytes = 256 * 1024;

        /// <summary>資料夾裡的 README.md（檔名大小寫不拘），沒有回傳 null</summary>
        static string FindAlbumNoteFile(string folderPath)
        {
            return Directory.EnumerateFiles(folderPath)
                .FirstOrDefault(f => string.Equals(Path.GetFileName(f), "README.md", StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>讀專輯介紹並轉成 HTML；沒有檔案、內容是空白或讀取失敗都回傳 null。原文（raw）只給管理者，編輯用</summary>
        object BuildAlbumNote(string folderPath)
        {
            try
            {
                string file = FindAlbumNoteFile(folderPath);
                if (file == null || new FileInfo(file).Length > AlbumNoteReadMaxBytes)
                {
                    return null;
                }
                string text = TextDecoder.Decode(System.IO.File.ReadAllBytes(file));
                if (string.IsNullOrWhiteSpace(text))
                {
                    return null;
                }
                return new
                {
                    html = Markdown.ToHtml(text, TextPreviewMarkdownPipeline),
                    raw = User.IsInRole("Admin") ? text : null
                };
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "讀取專輯介紹失敗：" + folderPath);
                return null;
            }
        }

        /// <summary>
        /// 管理者新增／修改／清空專輯介紹（資料夾裡的 README.md）。text 是空白就刪掉檔案；只限專輯頁（CUE 專輯不支援）。
        /// 先寫到系統暫存目錄再搬進去，跟換封面一樣，避免檔案監看器看到寫到一半的檔案。
        /// </summary>
        [HttpPost]
        [Route("api/albumnote")]
        [UserAuthorize]
        public IActionResult SetAlbumNote([FromBody] AlbumNoteInputModel model)
        {
            if (User.IsInRole("Admin") == false)
            {
                return StatusCode(403);
            }
            if (model == null || string.IsNullOrEmpty(model.id))
            {
                return BadRequest("參數錯誤");
            }
            string folderPath = fimgr.GetPath(model.id);
            if (string.IsNullOrEmpty(folderPath) || Directory.Exists(folderPath) == false)
            {
                return NotFound("找不到這個資料夾");
            }
            if (IsAlbumFolder(model.id, folderPath) == false)
            {
                return BadRequest("這個資料夾不支援專輯介紹");
            }
            string existing = FindAlbumNoteFile(folderPath);
            string text = (model.text ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n').TrimEnd();
            if (string.IsNullOrWhiteSpace(text))
            {
                if (existing != null)
                {
                    try
                    {
                        System.IO.File.Delete(existing);
                    }
                    catch (Exception ex)
                    {
                        logger.Error(ex, "刪除專輯介紹失敗：" + existing);
                        return StatusCode(500, "刪除失敗，請確認資料夾可以寫入");
                    }
                    logger.Info("清空專輯介紹：" + existing + "（" + User.Identity.Name + "）");
                }
                return Ok(new { ok = true, note = (object)null });
            }
            byte[] data = new UTF8Encoding(false).GetBytes(text.Replace("\n", "\r\n") + "\r\n");
            if (data.Length > AlbumNoteMaxBytes)
            {
                return BadRequest("內容太長（上限 64 KB）");
            }
            string target = existing ?? Path.Combine(folderPath, "README.md");
            string temp = Path.Combine(Path.GetTempPath(), "uni2share-note-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                System.IO.File.WriteAllBytes(temp, data);
                System.IO.File.Move(temp, target, true);
            }
            catch (Exception ex)
            {
                logger.Error(ex, "寫入專輯介紹失敗：" + target);
                try { System.IO.File.Delete(temp); } catch (Exception) { }
                return StatusCode(500, "寫入失敗，請確認資料夾可以寫入");
            }
            logger.Info("更新專輯介紹：" + target + "（" + User.Identity.Name + "）");
            return Ok(new { ok = true, note = BuildAlbumNote(folderPath) });
        }

        public class AlbumNoteInputModel
        {
            public string id { get; set; }
            public string text { get; set; }
        }

        public class MagnetInputModel
        {
            /// <summary>新增時是資料夾 id，取消時是任務 id</summary>
            public string id { get; set; }
            public string magnet { get; set; }
        }

        public class CoverSetInputModel
        {
            public string id { get; set; }
            public string url { get; set; }
        }

        public class UnplayableInputModel
        {
            public string id { get; set; }
            public bool value { get; set; }
        }

        public class CueOpenModel
        {
            public string id { get; set; }
        }

        public class AlbumLoudnessModel
        {
            public List<string> ids { get; set; }
        }

        public class TranscodeStatusModel
        {
            public List<string> ids { get; set; }
            public string first { get; set; }
        }

        public class PlayDiagModel
        {
            public string path { get; set; }
            public string evt { get; set; }
            public string detail { get; set; }
        }

        #endregion
    }
}
