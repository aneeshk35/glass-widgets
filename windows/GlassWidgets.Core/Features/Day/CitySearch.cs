using System.Globalization;
using System.Text;

namespace GlassWidgets.Features.Day;

/// <summary>Finds a time zone by city. Windows can't list the world's zone names (only its own), so they're here, and so
/// are the big cities that don't have a zone named after them.</summary>
public static class CitySearch
{
    public sealed record City(string Name, string Zone)
    {
        /// <summary>"Asia", "America".</summary>
        public string Region => Zone.Contains('/') ? Zone[..Zone.IndexOf('/')] : "";
    }

    // ---- Zones by name

    /// <summary>Zones whose name changed over the years. Which one a PC knows depends on how old its Windows is.</summary>
    private static readonly (string, string)[] Renamed =
    [
        ("Europe/Kyiv", "Europe/Kiev"), ("Asia/Kolkata", "Asia/Calcutta"), ("Asia/Ho_Chi_Minh", "Asia/Saigon"), ("Asia/Kathmandu", "Asia/Katmandu"), ("Asia/Yangon", "Asia/Rangoon"),
        ("America/Nuuk", "America/Godthab"), ("Pacific/Pohnpei", "Pacific/Ponape"), ("Pacific/Chuuk", "Pacific/Truk"), ("Pacific/Kanton", "Pacific/Enderbury"), ("Atlantic/Faroe", "Atlantic/Faeroe"),
        ("Africa/Asmara", "Africa/Asmera"), ("America/Argentina/Buenos_Aires", "America/Buenos_Aires"), ("America/Indiana/Indianapolis", "America/Indianapolis"),
        ("America/Kentucky/Louisville", "America/Louisville"), ("America/Ciudad_Juarez", "America/Ojinaga"), ("America/Coyhaique", "America/Punta_Arenas"), ("Asia/Qostanay", "Asia/Qyzylorda"),
    ];

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, TimeZoneInfo?> Known = new();

    /// <summary>The zone with this name, or null when this PC doesn't know it.</summary>
    public static TimeZoneInfo? Zone(string id) => Known.GetOrAdd(id, static id =>
    {
        var other = Renamed.Where(r => r.Item1 == id || r.Item2 == id).Select(r => r.Item1 == id ? r.Item2 : r.Item1).FirstOrDefault();
        return TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone) || (other != null && TimeZoneInfo.TryFindSystemTimeZoneById(other, out zone)) ? zone : null;
    });

    // ---- Cities

    public static readonly City[] All = Everything();

    private static City[] Everything()
    {
        var named = Names.SelectMany(r => r.Item2.Split(' ').Select(n => $"{r.Item1}/{n}")).Select(z => new City(CityOf(z), z)).ToList();
        var names = named.Select(c => c.Name).ToHashSet();
        return [.. named, .. Extra.SelectMany(e => e.Item2.Split(", ").Select(n => new City(n, e.Item1))).Where(c => !names.Contains(c.Name)), new City("UTC", "UTC")];
    }

    /// <summary>"America/Argentina/Buenos_Aires" to "Buenos Aires".</summary>
    public static string CityOf(string zone) => zone[(zone.LastIndexOf('/') + 1)..].Replace('_', ' ');

    /// <summary>Names that start with the text come first, then ones with a word that does, then zone letters such as CET.</summary>
    public static List<City> Find(string text, int limit = 6)
    {
        var q = Plain(text);
        if (q.Length == 0) return [];
        List<City> starts = [], inside = [];
        foreach (var c in All)
        {
            var name = Plain(c.Name);
            if (name.StartsWith(q, StringComparison.Ordinal)) starts.Add(c);
            else if (name.Contains(" " + q, StringComparison.Ordinal) || name.Contains("-" + q, StringComparison.Ordinal)) inside.Add(c);
        }
        // An exact match first, then shorter names.
        var found = starts.OrderBy(c => c.Name.Length).ThenBy(c => c.Name, StringComparer.Ordinal).Concat(inside).ToList();
        if (Letters.TryGetValue(text.Trim().ToUpperInvariant(), out var zone))
        {
            var c = new City(CityOf(zone), zone);
            found.Remove(c);
            found.Insert(found.Count > 0 && Plain(found[0].Name) == q ? 1 : 0, c);
        }
        // Only the few that are shown are looked up, since each one reads the registry.
        return [.. found.Where(c => Zone(c.Zone) != null).Take(limit)];
    }

    /// <summary>Without accents and capitals.</summary>
    private static string Plain(string s)
    {
        var b = new StringBuilder();
        foreach (var c in s.Trim().Normalize(NormalizationForm.FormD)) if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) b.Append(char.ToLowerInvariant(c));
        return b.ToString();
    }

    private static readonly Dictionary<string, string> Letters = new()
    {
        ["ADT"] = "America/Halifax", ["AEDT"] = "Australia/Sydney", ["AEST"] = "Australia/Sydney", ["AKDT"] = "America/Juneau", ["AKST"] = "America/Juneau",
        ["ART"] = "America/Argentina/Buenos_Aires", ["AST"] = "America/Halifax", ["AWST"] = "Australia/Perth", ["BDT"] = "Asia/Dhaka", ["BRT"] = "America/Sao_Paulo",
        ["BST"] = "Europe/London", ["CAT"] = "Africa/Harare", ["CDT"] = "America/Chicago", ["CEST"] = "Europe/Paris", ["CET"] = "Europe/Paris", ["CLT"] = "America/Santiago",
        ["COT"] = "America/Bogota", ["CST"] = "America/Chicago", ["EAT"] = "Africa/Nairobi", ["EDT"] = "America/New_York", ["EEST"] = "Europe/Athens", ["EET"] = "Europe/Athens",
        ["EST"] = "America/New_York", ["GMT"] = "Europe/London", ["GST"] = "Asia/Dubai", ["HKT"] = "Asia/Hong_Kong", ["HST"] = "Pacific/Honolulu", ["ICT"] = "Asia/Bangkok",
        ["IRST"] = "Asia/Tehran", ["IST"] = "Asia/Kolkata", ["JST"] = "Asia/Tokyo", ["KST"] = "Asia/Seoul", ["MDT"] = "America/Denver", ["MSK"] = "Europe/Moscow",
        ["MST"] = "America/Phoenix", ["NDT"] = "America/St_Johns", ["NST"] = "America/St_Johns", ["NZDT"] = "Pacific/Auckland", ["NZST"] = "Pacific/Auckland",
        ["PDT"] = "America/Los_Angeles", ["PET"] = "America/Lima", ["PHT"] = "Asia/Manila", ["PKT"] = "Asia/Karachi", ["PST"] = "America/Los_Angeles", ["SAST"] = "Africa/Johannesburg",
        ["SGT"] = "Asia/Singapore", ["TRT"] = "Europe/Istanbul", ["WAT"] = "Africa/Lagos", ["WEST"] = "Europe/Lisbon", ["WET"] = "Europe/Lisbon", ["WIB"] = "Asia/Jakarta",
    };

    private static (string, string)[] Names =>
    [
        ("Africa", "Abidjan Accra Addis_Ababa Algiers Asmara Bamako Bangui Banjul Bissau Blantyre Brazzaville Bujumbura Cairo Casablanca Ceuta Conakry Dakar Dar_es_Salaam Djibouti Douala "
            + "El_Aaiun Freetown Gaborone Harare Johannesburg Juba Kampala Khartoum Kigali Kinshasa Lagos Libreville Lome Luanda Lubumbashi Lusaka Malabo Maputo Maseru Mbabane Mogadishu "
            + "Monrovia Nairobi Ndjamena Niamey Nouakchott Ouagadougou Porto-Novo Sao_Tome Tripoli Tunis Windhoek"),
        ("America", "Adak Anchorage Anguilla Antigua Araguaina Argentina/Buenos_Aires Argentina/Catamarca Argentina/Cordoba Argentina/Jujuy Argentina/La_Rioja Argentina/Mendoza "
            + "Argentina/Rio_Gallegos Argentina/Salta Argentina/San_Juan Argentina/San_Luis Argentina/Tucuman Argentina/Ushuaia Aruba Asuncion Atikokan Bahia Bahia_Banderas Barbados "
            + "Belem Belize Blanc-Sablon Boa_Vista Bogota Boise Cambridge_Bay Campo_Grande Cancun Caracas Cayenne Cayman Chicago Chihuahua Ciudad_Juarez Costa_Rica Coyhaique Creston "
            + "Cuiaba Curacao Danmarkshavn Dawson Dawson_Creek Denver Detroit Dominica Edmonton Eirunepe El_Salvador Fort_Nelson Fortaleza Glace_Bay Goose_Bay Grand_Turk Grenada "
            + "Guadeloupe Guatemala Guayaquil Guyana Halifax Havana Hermosillo Indiana/Indianapolis Indiana/Knox Indiana/Marengo Indiana/Petersburg Indiana/Tell_City Indiana/Vevay "
            + "Indiana/Vincennes Indiana/Winamac Inuvik Iqaluit Jamaica Juneau Kentucky/Louisville Kentucky/Monticello Kralendijk La_Paz Lima Los_Angeles Lower_Princes Maceio Managua "
            + "Manaus Marigot Martinique Matamoros Mazatlan Menominee Merida Metlakatla Mexico_City Miquelon Moncton Monterrey Montevideo Montreal Montserrat Nassau New_York Nome "
            + "Noronha North_Dakota/Beulah North_Dakota/Center North_Dakota/New_Salem Nuuk Ojinaga Panama Paramaribo Phoenix Port-au-Prince Port_of_Spain Porto_Velho Puerto_Rico "
            + "Punta_Arenas Rankin_Inlet Recife Regina Resolute Rio_Branco Santarem Santiago Santo_Domingo Sao_Paulo Scoresbysund Sitka St_Barthelemy St_Johns St_Kitts St_Lucia "
            + "St_Thomas St_Vincent Swift_Current Tegucigalpa Thule Thunder_Bay Tijuana Toronto Tortola Vancouver Whitehorse Winnipeg Yakutat Yellowknife"),
        ("Antarctica", "Casey Davis DumontDUrville Macquarie Mawson McMurdo Palmer Rothera Syowa Troll Vostok"),
        ("Arctic", "Longyearbyen"),
        ("Asia", "Aden Almaty Amman Anadyr Aqtau Aqtobe Ashgabat Atyrau Baghdad Bahrain Baku Bangkok Barnaul Beirut Bishkek Brunei Chita Choibalsan Chongqing Colombo Damascus Dhaka Dili "
            + "Dubai Dushanbe Famagusta Gaza Harbin Hebron Ho_Chi_Minh Hong_Kong Hovd Irkutsk Jakarta Jayapura Jerusalem Kabul Kamchatka Karachi Kashgar Kathmandu Khandyga Krasnoyarsk "
            + "Kuala_Lumpur Kuching Kuwait Macau Magadan Makassar Manila Muscat Nicosia Novokuznetsk Novosibirsk Omsk Oral Phnom_Penh Pontianak Pyongyang Qatar Qostanay Qyzylorda Riyadh "
            + "Sakhalin Samarkand Seoul Shanghai Singapore Srednekolymsk Taipei Tashkent Tbilisi Tehran Thimphu Tokyo Tomsk Ulaanbaatar Urumqi Ust-Nera Vientiane Vladivostok Yakutsk "
            + "Yangon Yekaterinburg Yerevan"),
        ("Atlantic", "Azores Bermuda Canary Cape_Verde Faroe Madeira Reykjavik South_Georgia St_Helena Stanley"),
        ("Australia", "Adelaide Brisbane Broken_Hill Darwin Eucla Hobart Lindeman Lord_Howe Melbourne Perth Sydney"),
        ("Europe", "Amsterdam Andorra Astrakhan Athens Belgrade Berlin Bratislava Brussels Bucharest Budapest Busingen Chisinau Copenhagen Dublin Gibraltar Guernsey Helsinki Isle_of_Man "
            + "Istanbul Jersey Kaliningrad Kirov Kyiv Lisbon Ljubljana London Luxembourg Madrid Malta Mariehamn Minsk Monaco Moscow Oslo Paris Podgorica Prague Riga Rome Samara "
            + "San_Marino Sarajevo Saratov Simferopol Skopje Sofia Stockholm Tallinn Tirane Ulyanovsk Vaduz Vatican Vienna Vilnius Volgograd Warsaw Zagreb Zurich"),
        ("Indian", "Antananarivo Chagos Christmas Cocos Comoro Kerguelen Mahe Maldives Mauritius Mayotte Reunion"),
        ("Pacific", "Apia Auckland Bougainville Chatham Chuuk Easter Efate Fakaofo Fiji Funafuti Galapagos Gambier Guadalcanal Guam Honolulu Johnston Kanton Kiritimati Kosrae Kwajalein Majuro "
            + "Marquesas Midway Nauru Niue Norfolk Noumea Pago_Pago Palau Pitcairn Pohnpei Port_Moresby Rarotonga Saipan Tahiti Tarawa Tongatapu Wake Wallis"),
    ];

    private static (string, string)[] Extra =>
    [
        ("America/Los_Angeles", "San Francisco, San Diego, San Jose, Seattle, Portland, Las Vegas, Sacramento"), ("America/Denver", "Salt Lake City, Albuquerque"),
        ("America/Chicago", "Austin, Dallas, Houston, San Antonio, Minneapolis, Nashville, New Orleans, St. Louis, Kansas City, Milwaukee"),
        ("America/New_York", "Boston, Washington, Philadelphia, Miami, Atlanta, Orlando, Tampa, Charlotte, Raleigh, Pittsburgh, Cleveland, Columbus, Baltimore"),
        ("America/Toronto", "Ottawa, Quebec City"), ("America/Edmonton", "Calgary"), ("America/Mexico_City", "Guadalajara"), ("America/Sao_Paulo", "Rio de Janeiro, Brasilia"),
        ("America/Bogota", "Medellin"), ("America/Guayaquil", "Quito"), ("Europe/London", "Manchester, Edinburgh, Birmingham, Bristol, Glasgow, Cambridge, Oxford"),
        ("Europe/Berlin", "Munich, Hamburg, Frankfurt, Cologne, Stuttgart"), ("Europe/Madrid", "Barcelona, Valencia, Seville"), ("Europe/Paris", "Lyon, Marseille, Toulouse"),
        ("Europe/Rome", "Milan, Turin, Naples, Florence"), ("Europe/Amsterdam", "Rotterdam, The Hague"), ("Europe/Zurich", "Geneva, Basel"), ("Europe/Stockholm", "Gothenburg"),
        ("Europe/Warsaw", "Krakow, Wroclaw, Gdansk"), ("Europe/Lisbon", "Porto"), ("Europe/Istanbul", "Ankara"), ("Europe/Moscow", "Saint Petersburg"), ("Europe/Kyiv", "Lviv"),
        ("Asia/Jerusalem", "Tel Aviv, Haifa"), ("Asia/Dubai", "Abu Dhabi"), ("Asia/Riyadh", "Jeddah"), ("Asia/Karachi", "Lahore, Islamabad"),
        ("Asia/Kolkata", "Mumbai, Delhi, New Delhi, Bangalore, Bengaluru, Hyderabad, Chennai, Pune, Kolkata"), ("Asia/Shanghai", "Beijing, Shenzhen, Guangzhou, Hangzhou, Chengdu"),
        ("Asia/Tokyo", "Osaka, Kyoto"), ("Asia/Seoul", "Busan"), ("Asia/Ho_Chi_Minh", "Hanoi, Da Nang, Saigon, Ho Chi Minh City"), ("Asia/Makassar", "Bali, Denpasar"), ("Asia/Manila", "Cebu"),
        ("Asia/Kathmandu", "Pokhara"), ("Africa/Lagos", "Abuja"), ("Africa/Johannesburg", "Cape Town, Durban"), ("Australia/Sydney", "Canberra"),
        ("Pacific/Auckland", "Wellington, Christchurch"), ("Pacific/Honolulu", "Hawaii"),
    ];
}
