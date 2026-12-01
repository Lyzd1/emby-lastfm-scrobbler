using System.Runtime.Serialization;

namespace Emby.Plugins.Lastfm.Lastfm
{
    /// <summary>
    /// Tolerant envelope shared by every Last.fm JSON response we consume.
    /// ServiceStack.Text (used by Emby's IJsonSerializer) fills only the
    /// properties present in the payload.
    /// </summary>
    public sealed class LastfmApiResponse
    {
        public int? error { get; set; }

        public string message { get; set; }

        public LastfmResults results { get; set; }

        public LastfmArtistInfo artist { get; set; }

        public LastfmAlbumInfo album { get; set; }
    }

    public sealed class LastfmAlbumInfo
    {
        public string name { get; set; }

        public string playcount { get; set; }

        public LastfmImage[] image { get; set; }
    }

    public sealed class LastfmImage
    {
        public string size { get; set; }

        [DataMember(Name = "#text")]
        public string text { get; set; }
    }

    public sealed class LastfmResults
    {
        public LastfmArtistMatches artistmatches { get; set; }
    }

    public sealed class LastfmArtistMatches
    {
        public LastfmArtistSearchItem[] artist { get; set; }
    }

    public sealed class LastfmArtistSearchItem
    {
        public string name { get; set; }

        public string listeners { get; set; }
    }

    public sealed class LastfmArtistInfo
    {
        public string name { get; set; }

        public LastfmArtistStats stats { get; set; }

        public LastfmImage[] image { get; set; }
    }

    public sealed class LastfmArtistStats
    {
        public string listeners { get; set; }

        public string playcount { get; set; }
    }
}
