using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Model.LiveTv;
using Microsoft.Extensions.Logging;
using TVHeadEnd.HTSP;

namespace TVHeadEnd.DataHelper
{
    public class ChannelDataHelper
    {
        private readonly ILogger<ChannelDataHelper> _logger;
        private readonly Dictionary<int, HTSMessage> _data;
        private string _channelType4Other = "Ignore";
        private bool _includeUnnumberedChannels = true;

        public ChannelDataHelper(ILogger<ChannelDataHelper> logger)
        {
            _logger = logger;

            _data = new Dictionary<int, HTSMessage>();
        }

        public void SetChannelType4Other(string? channelType4Other)
        {
            _channelType4Other = channelType4Other ?? "Ignore";
        }

        public void SetIncludeUnnumberedChannels(bool includeUnnumberedChannels)
        {
            _includeUnnumberedChannels = includeUnnumberedChannels;
        }

        public void Add(HTSMessage message)
        {
            lock (_data)
            {
                try
                {
                    int channelID = message.GetInt("channelId");
                    _data[channelID] = message.Method != "channelAdd" && _data.TryGetValue(channelID, out var storedMessage)
                        ? storedMessage.Merge(message)
                        : message;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "[TVHclient] ChannelDataHelper.Add: exception caught. HTSMessage: {M} ", message);
                }
            }
        }

        internal void Delete(int channelId)
        {
            lock (_data)
            {
                _data.Remove(channelId);
            }
        }

        public IEnumerable<ChannelInfo> BuildChannelInfos(CancellationToken cancellationToken)
        {
            KeyValuePair<int, HTSMessage>[] snapshot;
            lock (_data)
            {
                snapshot = _data.ToArray();
            }

            List<ChannelInfo> result = new List<ChannelInfo>();
            foreach (KeyValuePair<int, HTSMessage> entry in snapshot)
            {
                cancellationToken.ThrowIfCancellationRequested();

                HTSMessage m = entry.Value;

                try
                {
                    // Filter the merged snapshot so a number-only update can restore a channel.
                    if (!_includeUnnumberedChannels && m.GetInt("channelNumber", 0) <= 0)
                    {
                        continue;
                    }

                    ChannelInfo ci = new ChannelInfo();
                    ci.Id = string.Empty + entry.Key;

                    ci.ImageUrl = m.GetString("channelIcon", null);

                    if (m.ContainsField("channelName"))
                    {
                        string? name = m.GetString("channelName");
                        if (string.IsNullOrEmpty(name))
                        {
                            continue;
                        }

                        ci.Name = m.GetString("channelName");
                    }

                    // TVHeadend reports 0 for channels without a number; leave Number
                    // empty in that case so Jellyfin sorts them by name.
                    if (m.ContainsField("channelNumber") && m.GetInt("channelNumber") > 0)
                    {
                        int channelNumber = m.GetInt("channelNumber");
                        ci.Number = string.Empty + channelNumber;
                        if (m.ContainsField("channelNumberMinor"))
                        {
                            int channelNumberMinor = m.GetInt("channelNumberMinor");
                            ci.Number = ci.Number + "." + channelNumberMinor;
                        }
                    }

                    bool serviceFound = false;
                    if (m.ContainsField("services"))
                    {
                        IList? tunerInfoList = m.GetList("services");
                        if (tunerInfoList != null && tunerInfoList.Count > 0)
                        {
                            HTSMessage? firstServiceInList = tunerInfoList[0] as HTSMessage;
                            if (firstServiceInList != null && firstServiceInList.ContainsField("type"))
                            {
                                string? type = firstServiceInList.GetString("type")?.ToLowerInvariant();
                                switch (type)
                                {
                                    case "radio":
                                        ci.ChannelType = ChannelType.Radio;
                                        serviceFound = true;
                                        break;
                                    case "sdtv":
                                    case "hdtv":
                                    case "fhdtv":
                                    case "uhdtv":
                                        ci.ChannelType = ChannelType.TV;
                                        ci.IsHD = type != "sdtv";
                                        serviceFound = true;
                                        break;
                                    case "other":
                                        switch (_channelType4Other.ToLowerInvariant())
                                        {
                                            case "tv":
                                                _logger.LogDebug("[TVHclient] ChannelDataHelper: map service tag 'Other' to 'TV'");
                                                ci.ChannelType = ChannelType.TV;
                                                serviceFound = true;
                                                break;
                                            case "radio":
                                                _logger.LogDebug("[TVHclient] ChannelDataHelper: map service tag 'Other' to 'Radio'");
                                                ci.ChannelType = ChannelType.Radio;
                                                serviceFound = true;
                                                break;
                                            default:
                                                _logger.LogDebug("[TVHclient] ChannelDataHelper: don't map service tag 'Other' - will be ignored");
                                                break;
                                        }

                                        break;
                                    default:
                                        _logger.LogDebug("[TVHclient] ChannelDataHelper: unkown service tag '{Tag}' - will be ignored.", type);
                                        break;
                                }
                            }
                        }
                    }

                    if (!serviceFound)
                    {
                        _logger.LogDebug("[TVHclient] ChannelDataHelper: unable to detect service-type (tvheadend tag) from service list. HTSMessage: {M}", m);
                        continue;
                    }

                    _logger.LogDebug("[TVHclient] ChannelDataHelper: adding channel: {M}", ci.Name);

                    result.Add(ci);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "[TVHclient] ChannelDataHelper.BuildChannelInfos: exception caught. HTSMessage: {M}", m);
                }
            }

            return result;
        }
    }
}
