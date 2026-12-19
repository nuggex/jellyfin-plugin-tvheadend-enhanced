using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Model.LiveTv;
using Microsoft.Extensions.Logging;
using TVHeadEnd.HTSP;

namespace TVHeadEnd.DataHelper
{
    public class DvrDataHelper
    {
        private readonly System.Runtime.CompilerServices.ConditionalWeakTable<HTSMessage, MyRecordingInfo> _recordings = new();
        private readonly ILogger<DvrDataHelper> _logger;
        private readonly Dictionary<string, HTSMessage> _data;

        private readonly DateTime _initialDateTimeUTC = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        public DvrDataHelper(ILogger<DvrDataHelper> logger)
        {
            _logger = logger;
            _data = new Dictionary<string, HTSMessage>();
        }

        public void DvrEntryAdd(HTSMessage message)
        {
            string? id = message.GetString("id", null);
            if (id == null)
            {
                _logger.LogDebug("[TVHclient] DvrDataHelper: entry without an id - skipping");
                return;
            }

            lock (_data)
            {
                _data[id] = message;
            }
        }

        public void DvrEntryUpdate(HTSMessage message)
        {
            string? id = message.GetString("id", null);
            if (id == null)
            {
                _logger.LogDebug("[TVHclient] DvrDataHelper: entry without an id - skipping");
                return;
            }

            lock (_data)
            {
                if (!_data.TryGetValue(id, out HTSMessage? oldMessage) || oldMessage == null)
                {
                    _logger.LogDebug("[TVHclient] DvrDataHelper.dvrEntryUpdate id not in database - skipping");
                    return;
                }

                _data[id] = oldMessage.Merge(message);
            }
        }

        public void DvrEntryDelete(HTSMessage message)
        {
            string? id = message.GetString("id", null);
            if (id == null)
            {
                _logger.LogDebug("[TVHclient] DvrDataHelper: entry without an id - skipping");
                return;
            }

            lock (_data)
            {
                _data.Remove(id);
            }
        }

        public IEnumerable<MyRecordingInfo> BuildDvrInfos(CancellationToken cancellationToken)
        {
            KeyValuePair<string, HTSMessage>[] snapshot;
            lock (_data)
            {
                snapshot = _data.ToArray();
            }

            List<MyRecordingInfo> result = new List<MyRecordingInfo>();
            foreach (KeyValuePair<string, HTSMessage> entry in snapshot)
            {
                cancellationToken.ThrowIfCancellationRequested();

                HTSMessage m = entry.Value;
                if (_recordings.TryGetValue(m, out var cached))
                {
                    result.Add(cached.Copy());
                    continue;
                }

                MyRecordingInfo ri = new MyRecordingInfo();

                try
                {
                    if (m.ContainsField("error"))
                    {
                        // When TVHeadend recordings are removed, their info can
                        // still be kept around with a status of "completed".
                        // The only way to identify them is from the error string
                        // which is set to "File missing". Use that to not show
                        // non-existing deleted recordings.
                        if (m.GetString("error")?.Contains("missing", StringComparison.Ordinal) == true)
                        {
                            continue;
                        }
                    }
                }
                catch (InvalidCastException)
                {
                }

                try
                {
                    if (m.ContainsField("id"))
                    {
                        ri.Id = string.Empty + m.GetInt("id");
                    }
                }
                catch (InvalidCastException)
                {
                }

                try
                {
                    if (m.ContainsField("path"))
                    {
                        ri.Path = string.Empty + m.GetString("path");
                    }
                }
                catch (InvalidCastException)
                {
                }

                try
                {
                    if (m.ContainsField("url"))
                    {
                        ri.Url = string.Empty + m.GetString("url");
                    }
                }
                catch (InvalidCastException)
                {
                }

                try
                {
                    if (m.ContainsField("channel"))
                    {
                        ri.ChannelId = string.Empty + m.GetInt("channel");
                    }
                }
                catch (InvalidCastException)
                {
                }

                try
                {
                    if (m.ContainsField("start"))
                    {
                        long unixUtc = m.GetLong("start");
                        ri.StartDate = _initialDateTimeUTC.AddSeconds(unixUtc).ToUniversalTime();
                    }
                }
                catch (InvalidCastException)
                {
                }

                try
                {
                    if (m.ContainsField("stop"))
                    {
                        long unixUtc = m.GetLong("stop");
                        ri.EndDate = _initialDateTimeUTC.AddSeconds(unixUtc).ToUniversalTime();
                    }
                }
                catch (InvalidCastException)
                {
                }

                try
                {
                    if (m.ContainsField("title"))
                    {
                        ri.Name = m.GetString("title");
                    }
                }
                catch (InvalidCastException)
                {
                }

                try
                {
                    // Up to HTSP v31 "description" is a collapsed fallback of
                    // description/summary/subtitle; from v32 on the three fields are
                    // independent, so fall back to keep an overview in both layouts.
                    ri.Overview = m.GetString("description", null)
                        ?? m.GetString("summary", null)
                        ?? m.GetString("subtitle", null);
                }
                catch (InvalidCastException)
                {
                }

                try
                {
                    if (m.ContainsField("subtitle"))
                    {
                        ri.EpisodeTitle = m.GetString("subtitle");
                        ri.IsSeries = true;
                    }
                }
                catch (InvalidCastException)
                {
                }

                // TVHeadend sends a recording's artwork as "image" (the poster, or the EPG
                // still it was recorded from) and "fanartImage" (a wide backdrop). A channel
                // item carries a single image, which Jellyfin stores as the item's Primary
                // (poster) image, so take the poster and only fall back to the fanart when
                // there is no poster at all. The value may be an imagecache reference
                // relative to the web root; HTSConnectionHandler resolves it into an
                // absolute URL.
                string? image = m.GetString("image", null);
                if (string.IsNullOrEmpty(image))
                {
                    image = m.GetString("fanartImage", null);
                }

                ri.ImageUrl = string.IsNullOrEmpty(image) ? null : image;
                ri.HasImage = !string.IsNullOrEmpty(image);

                try
                {
                    if (m.ContainsField("state"))
                    {
                        string? state = m.GetString("state");
                        switch (state)
                        {
                            case "completed":
                                ri.Status = RecordingStatus.Completed;
                                break;
                            case "scheduled":
                                ri.Status = RecordingStatus.New;
                                continue;
                            // break;
                            case "missed":
                                ri.Status = RecordingStatus.Error;
                                break;
                            case "recording":
                                ri.Status = RecordingStatus.InProgress;
                                break;

                            default:
                                _logger.LogCritical("[TVHclient] DvrDataHelper.buildDvrInfos: state '{State}' not handled", state);
                                continue;
                                // break;
                        }
                    }
                }
                catch (InvalidCastException)
                {
                }

                // Path must not be set to force emby use of the LiveTvService methods!!!!
                // if (m.ContainsField("path"))
                // {
                //    ri.Path = m.GetString("path");
                // }

                try
                {
                    if (m.ContainsField("autorecId"))
                    {
                        ri.SeriesTimerId = m.GetString("autorecId");
                    }
                }
                catch (InvalidCastException)
                {
                }

                try
                {
                    if (m.ContainsField("eventId"))
                    {
                        ri.ProgramId = string.Empty + m.GetInt("eventId");
                    }
                }
                catch (InvalidCastException)
                {
                }

                /*
                        public ProgramAudio? Audio { get; set; }
                        public ChannelType ChannelType { get; set; }
                        public float? CommunityRating { get; set; }
                        public List<string> Genres { get; set; }
                        public bool? IsHD { get; set; }
                        public bool IsKids { get; set; }
                        public bool IsLive { get; set; }
                        public bool IsMovie { get; set; }
                        public bool IsNews { get; set; }
                        public bool IsPremiere { get; set; }
                        public bool IsRepeat { get; set; }
                        public bool IsSeries { get; set; }
                        public bool IsSports { get; set; }
                        public string OfficialRating { get; set; }
                        public DateTime? OriginalAirDate { get; set; }
                        public string Url { get; set; }
                 */

                _recordings.AddOrUpdate(m, ri);
                result.Add(ri.Copy());
            }

            return result;
        }

        public IEnumerable<TimerInfo> BuildPendingTimersInfos(CancellationToken cancellationToken)
        {
            KeyValuePair<string, HTSMessage>[] snapshot;
            lock (_data)
            {
                snapshot = _data.ToArray();
            }

            List<TimerInfo> result = new List<TimerInfo>();
            foreach (KeyValuePair<string, HTSMessage> entry in snapshot)
            {
                cancellationToken.ThrowIfCancellationRequested();

                HTSMessage m = entry.Value;
                TimerInfo ti = new TimerInfo();

                try
                {
                    if (m.ContainsField("id"))
                    {
                        ti.Id = string.Empty + m.GetInt("id");
                    }
                }
                catch (InvalidCastException)
                {
                }

                try
                {
                    if (m.ContainsField("channel"))
                    {
                        ti.ChannelId = string.Empty + m.GetInt("channel");
                    }
                }
                catch (InvalidCastException)
                {
                }

                try
                {
                    if (m.ContainsField("start"))
                    {
                        long unixUtc = m.GetLong("start");
                        ti.StartDate = _initialDateTimeUTC.AddSeconds(unixUtc).ToUniversalTime();
                    }
                }
                catch (InvalidCastException)
                {
                }

                try
                {
                    if (m.ContainsField("stop"))
                    {
                        long unixUtc = m.GetLong("stop");
                        ti.EndDate = _initialDateTimeUTC.AddSeconds(unixUtc).ToUniversalTime();
                    }
                }
                catch (InvalidCastException)
                {
                }

                try
                {
                    if (m.ContainsField("title"))
                    {
                        ti.Name = m.GetString("title");
                    }
                }
                catch (InvalidCastException)
                {
                }

                try
                {
                    ti.Overview = m.GetString("description", null)
                        ?? m.GetString("summary", null)
                        ?? m.GetString("subtitle", null);
                }
                catch (InvalidCastException)
                {
                }

                try
                {
                    if (m.ContainsField("state"))
                    {
                        string? state = m.GetString("state");
                        switch (state)
                        {
                            case "scheduled":
                                ti.Status = RecordingStatus.New;
                                break;
                            default:
                                // only scheduled timers need to be delivered
                                continue;
                        }
                    }
                }
                catch (InvalidCastException)
                {
                }

                try
                {
                    if (m.ContainsField("startExtra"))
                    {
                        ti.PrePaddingSeconds = (int)m.GetLong("startExtra") * 60;
                        ti.IsPrePaddingRequired = true;
                    }
                }
                catch (InvalidCastException)
                {
                }

                try
                {
                    if (m.ContainsField("stopExtra"))
                    {
                        ti.PostPaddingSeconds = (int)m.GetLong("stopExtra") * 60;
                        ti.IsPostPaddingRequired = true;
                    }
                }
                catch (InvalidCastException)
                {
                }

                try
                {
                    if (m.ContainsField("priority"))
                    {
                        ti.Priority = m.GetInt("priority");
                    }
                }
                catch (InvalidCastException)
                {
                }

                try
                {
                    if (m.ContainsField("autorecId"))
                    {
                        ti.SeriesTimerId = m.GetString("autorecId");
                    }
                }
                catch (InvalidCastException)
                {
                }

                try
                {
                    if (m.ContainsField("eventId"))
                    {
                        ti.ProgramId = string.Empty + m.GetInt("eventId");
                    }
                }
                catch (InvalidCastException)
                {
                }

                result.Add(ti);
            }

            return result;
        }
    }
}
