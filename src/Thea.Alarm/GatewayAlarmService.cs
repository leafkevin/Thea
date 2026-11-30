using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Thea.Alarm;

public class GatewayAlarmService : IAlarmService
{
    private readonly IServiceProvider serviceProvider;
    private readonly Dictionary<string, AlarmChannel> channels = new();
    private readonly bool isEnabled;

    public GatewayAlarmService(IServiceProvider serviceProvider, IConfiguration configuration)
    {
        this.serviceProvider = serviceProvider;
        this.isEnabled = configuration.GetValue("Alarm:IsEnabled", true);

        var telegramChannels = configuration.GetSection("Alarm:Channels").Get<List<AlarmChannel<TelegramChannel>>>();
        if (telegramChannels == null || telegramChannels.Count == 0)
            throw new ArgumentNullException("appsettings.json中缺少配置项Alarm:Channels");
        telegramChannels = telegramChannels.FindAll(f => f.Type == "Telegram");
        if (telegramChannels != null && telegramChannels.Count > 0)
        {
            foreach (var channel in telegramChannels)
            {
                channel.Value.ChannelId = channel.ChannelId;
                this.channels[channel.ChannelId] = channel;
            }
        }
        var wechatChannels = configuration.GetSection("Alarm:Channels").Get<List<AlarmChannel<HttpPusherChannel>>>();
        wechatChannels = wechatChannels.FindAll(f => f.Type == "Wechat");
        if (wechatChannels != null && wechatChannels.Count > 0)
        {
            foreach (var channel in wechatChannels)
            {
                this.channels[channel.ChannelId] = channel;
            }
        }
    }
    public async Task PostAsync(AlarmRequest request)
    {
        if (!this.isEnabled) return;
        if (!this.channels.ContainsKey(request.ChannelId))
            throw new KeyNotFoundException($"ChannelId {request.ChannelId} is not configured.");

        var myChannel = this.channels[request.ChannelId];
        IAlarmService alarmService = null;
        var isUpgrading = false;
        switch (myChannel.Type)
        {
            case "Telegram":
                alarmService = this.serviceProvider.GetKeyedService<IAlarmService>(typeof(TelegramAlarmService));
                isUpgrading = true;
                break;
            case "Wechat":
                alarmService = this.serviceProvider.GetKeyedService<IAlarmService>(typeof(WechatAlarmService));
                break;
        }
        await alarmService.PostAsync(request);
        if (!isUpgrading || request.Level == 0)
            return;

        var channelValue = myChannel.Value as TelegramChannel;
        if (channelValue.UpgradingIds == null || channelValue.UpgradingIds.Count == 0)
            return;

        var highAlarmService = this.serviceProvider.GetKeyedService<IAlarmService>(typeof(WechatAlarmService));
        var maxLevel = channelValue.UpgradingIds.Count;
        for (int level = 1; level < maxLevel; level++)
        {
            var channelId = channelValue.UpgradingIds[level - 1];
            request.ChannelId = channelId;
            await highAlarmService.PostAsync(request);
        }
    }
    public string Escape(string message) => message;
}