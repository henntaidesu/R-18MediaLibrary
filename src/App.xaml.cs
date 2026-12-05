using System.Windows;
using R18MediaLibrary.Core;
using R18MediaLibrary.Services;

namespace R18MediaLibrary;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        Db.EnsureTables();
        I18n.InitLanguage();  // 创建窗口前加载已保存的语言
        // 设置中开启了自动下载时，随程序启动下载线程；否则由下载页"开始下载"按钮启动
        if (AppConfig.AutoDownload)
            DownloadEngine.Start();
        // 设置中开启了外部访问时，随程序启动内嵌 Web 服务
        if (AppConfig.WebEnabled)
            WebServer.StartFromConfig();
        // 上次退出时还在排队「搜索可用下载连接」的自动下载占位行：解析队列只在内存里，重启后要重新排上
        try { WebServer.ResumePendingAutoResolve(); }
        catch (Exception ex) { Logger.Error(ex, "恢复自动下载解析队列"); }
        // 后台补齐 DLsite 社团头像（查过的社团不会再发请求）；查完会自己再 Kick 一次图床
        DlsiteMakerIcon.Kick();
        // 后台给还没有主页记录的 FANBOX 作家补上主页（FANBOX / pawchive 外链 + FANBOX 上的显示名）
        MakerHomeService.Kick();
        // 开启了图床存储时，后台把新入库作品的封面补传上去（未开启为空操作）
        ImageHostService.Kick();
        // FANBOX 作家监控的轮询线程：到点就去 pawchive 看有没有新投稿，有就自动入队下载
        // （没有监控项时为空转；总开关关闭时只是不做事，手动「立即检查」仍可用）
        FanboxWatchService.Start();
        // Pixiv 收藏监控的轮询线程：到点就去看各账号有没有新收藏，有就慢速入队下载
        PixivWatchService.Start();
        // DLsite 社团监控的轮询线程：到点就重抓社团作品列表，有新作品就找下载源自动入队
        DlsiteWatchService.Start();
        // 账号 cookie 自动维护：定时检测已登录的站点，失效就从登录浏览器续上 / 用存着的账号密码重登
        AccountKeeper.Start();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        FanboxWatchService.Stop();
        PixivWatchService.Stop();
        DlsiteWatchService.Stop();
        AccountKeeper.Stop();
        ImageHostService.Stop();
        WebServer.Stop();
        Db.Checkpoint();
        base.OnExit(e);
    }
}
