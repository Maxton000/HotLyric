using HotLyric.Win32.Models.AppConfigurationModels;
using HotLyric.Win32.Utils.MediaSessions.SMTC;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Windows.Media.Control;

namespace HotLyric.Win32.Utils.AppConfigurations
{
    public class MediaSessionAppFactory
    {
        private readonly AppConfigurationManager appConfigurationManager;
        private readonly Version ZeroVersion = new Version(0, 0, 0, 0);

        public MediaSessionAppFactory(AppConfigurationManager appConfigurationManager)
        {
            this.appConfigurationManager = appConfigurationManager;
        }

        public async Task<IReadOnlyList<AppConfigurationModel.MediaSessionAppModel>> GetAllAppsAsync(CancellationToken cancellationToken = default)
        {
            var config = await appConfigurationManager.GetLocalConfigurationAsync(cancellationToken);
            var apps = config.AppConfiguration.MediaSessionApps;

            // 新增：网易云音乐桌面版（cloudmusic.exe）的会话支持。
            // 远程 / 内置 configuration.json 中只有 UWP 版网易云（1F8B0F94.122165AE053F_*），
            // 桌面版网易云音乐广播的 SMTC 会话 AUMID 是 "cloudmusic.exe"，匹配不到任何配置项而被直接忽略，
            // 表现为“读不到网易云的播放信息”。
            // 这里仿照 AMLyrics 的 smtc-helper：按 AppUserModelId 是否包含 cloudmusic / netease / 网易云 识别网易云会话。
            // 另外该客户端的 SMTC Timeline 不提供进度与时长（Start/End/Position 全为 0），
            // 因此进度模式使用 onlyUseTimer（与内置 neteasemusic_uwp 一致，等同于 AMLyrics 的本地进度插值）。
            if (!apps.Any(c => c.Match.Regex.IsMatch("cloudmusic.exe")))
            {
                var netEaseDesktopApp = new AppConfigurationModel.MediaSessionAppModel(
                    "cloudmusic_desktop",
                    MediaSessionType.SMTC_UnPackagedApp,
                    new AppConfigurationModel.MediaSessionAppInfoModel("网易云音乐", null, null),
                    new AppConfigurationModel.MediaSessionAppMatchModel(
                        new Regex("cloudmusic|netease|网易云", RegexOptions.IgnoreCase),
                        new Version(0, 0, 0, 0)),
                    new AppConfigurationModel.MediaSessionAppOptionsModel(
                        null,
                        MediaSessionPositionMode.OnlyUseTimer,
                        "AMLyrics",
                        false,
                        MediaPropertiesMode.Default));

                apps = apps.Append(netEaseDesktopApp).ToArray();
            }

            return apps;
        }

        public async Task<IReadOnlyList<(AppConfigurationModel.MediaSessionAppModel appModel, IReadOnlyList<GlobalSystemMediaTransportControlsSession> sessions)>> GetAppSessionPairs(
            IReadOnlyList<GlobalSystemMediaTransportControlsSession> sessions,
            CancellationToken cancellationToken = default)
        {
            var apps = await GetAllAppsAsync(cancellationToken);

            var list = new List<(AppConfigurationModel.MediaSessionAppModel, IReadOnlyList<GlobalSystemMediaTransportControlsSession>)>();
            var group = sessions.GroupBy(c => c.SourceAppUserModelId);

            foreach (var item in group)
            {
                foreach (var app in apps)
                {
                    if (app.Match.Regex.IsMatch(item.Key))
                    {
                        if (app.Match.MinSupportedVersion == ZeroVersion)
                        {
                            list.Add((app, item.ToArray()));
                        }
                        else if (app.SessionType == MediaSessionType.SMTC_PackagedApp)
                        {
                            try
                            {
                                var package = await ApplicationHelper.TryGetPackageFromAppUserModelIdAsync(item.Key, cancellationToken);
                                if (package != null)
                                {
                                    var packageVersion = package.Id.Version;
                                    var version = new Version(packageVersion.Major, packageVersion.Minor, packageVersion.Build, packageVersion.Revision);
                                    if (version >= app.Match.MinSupportedVersion)
                                    {
                                        list.Add((app, item.ToArray()));
                                    }
                                }
                            }
                            catch { }
                        }
                    }
                }
            }

            return list;
        }

        public async Task<SMTCManager> CreateSMTCManagerAsync(CancellationToken cancellationToken = default)
        {
            return await SMTCManager.CreateAsync(this, cancellationToken);
        }

    }
}
