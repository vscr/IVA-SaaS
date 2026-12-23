namespace IVA.HotelManagement.Core.Helpers;

/// <summary>
/// Pasaport MRZ'sindeki 3 harfli uyruk kodunu (ISO 3166-1 / ICAO 9303 alpha-3, ör. "DEU","SAU")
/// KBS ülke enum token'ına (bkz. <see cref="KbsCountries"/>) eşler. Eşleşme bulunamazsa null döner
/// ve admin ülkeyi elle seçer (OCR akışı zaten admin onayına dayanır).
/// </summary>
public static class KbsCountryIcao
{
    /// <summary>alpha-3 → KBS token. Bulunamazsa null.</summary>
    public static string? ToKbsToken(string? alpha3)
    {
        if (string.IsNullOrWhiteSpace(alpha3)) return null;
        return Map.TryGetValue(alpha3.Trim().ToUpperInvariant(), out var token) ? token : null;
    }

    private static readonly IReadOnlyDictionary<string, string> Map = new Dictionary<string, string>
    {
        ["TUR"] = "TURKIYE",
        ["AFG"] = "AFGHANISTAN", ["ALB"] = "ALBANIA", ["DZA"] = "ALGERIA", ["ASM"] = "AMERICAN_SAMOA",
        ["AND"] = "ANDORRA", ["AGO"] = "ANGOLA", ["AIA"] = "ANGUILLA", ["ATA"] = "ANTARCTICA",
        ["ATG"] = "ANTIGUA_AND_BARBUDA", ["ARG"] = "ARGENTINA", ["ARM"] = "ARMENIA", ["ABW"] = "ARUBA",
        ["AUS"] = "AUSTRALIA", ["AUT"] = "AUSTRIA", ["AZE"] = "AZERBAIJAN", ["BHS"] = "BAHAMAS",
        ["BHR"] = "BAHRAIN", ["BGD"] = "BANGLADESH", ["BRB"] = "BARBADOS", ["BLR"] = "BELARUS",
        ["BEL"] = "BELGIUM", ["BLZ"] = "BELIZE", ["BEN"] = "BENIN", ["BMU"] = "BERMUDA",
        ["BTN"] = "BHUTAN", ["BOL"] = "BOLIVIA", ["BIH"] = "BOSNIA_AND_HERZEGOVINA", ["BWA"] = "BOTSWANA",
        ["BVT"] = "BOUVET_ISLAND", ["BRA"] = "BRAZIL", ["IOT"] = "BRITISH_INDIAN_OCEAN_TERRITORY",
        ["BRN"] = "BRUNEI_DARUSSALAM", ["BGR"] = "BULGARIA", ["BFA"] = "BURKINA_FASO", ["BDI"] = "BURUNDI",
        ["KHM"] = "CAMBODIA", ["CMR"] = "CAMEROON", ["CAN"] = "CANADA", ["CPV"] = "CAPE_VERDE",
        ["CYM"] = "CAYMAN_ISLANDS", ["CAF"] = "CENTRAL_AFRICAN_REPUBLIC", ["TCD"] = "CHAD", ["CHL"] = "CHILE",
        ["CHN"] = "CHINA", ["CXR"] = "CHRISTMAS_ISLAND", ["CCK"] = "COCOS_KEELING_ISLANDS", ["COL"] = "COLOMBIA",
        ["COM"] = "COMOROS", ["COG"] = "CONGO_REPUBLIC_OF",
        ["COD"] = "CONGO_THE_DEMOCRATIC_REPUBLIC_OF_THE_formerly_Zaire", ["COK"] = "COOK_ISLANDS",
        ["CRI"] = "COSTA_RICA", ["CIV"] = "CÔTE_DIVOIRE_Ivory_Coast", ["HRV"] = "CROATIA_Hrvatska",
        ["CUB"] = "CUBA", ["CYP"] = "CYPRUS", ["CZE"] = "CZECH_REPUBLIC", ["DNK"] = "DENMARK",
        ["DJI"] = "DJIBOUTI", ["DMA"] = "DOMINICA", ["DOM"] = "DOMINICAN_REPUBLIC", ["ECU"] = "ECUADOR",
        ["EGY"] = "EGYPT", ["SLV"] = "EL_SALVADOR", ["GNQ"] = "EQUATORIAL_GUINEA", ["ERI"] = "ERITREA",
        ["EST"] = "ESTONIA", ["ETH"] = "ETHIOPIA", ["FRO"] = "FAEROE_ISLANDS", ["FLK"] = "FALKLAND_ISLANDS_MALVINAS",
        ["FJI"] = "FIJI", ["FIN"] = "FINLAND", ["FRA"] = "FRANCE", ["GUF"] = "FRENCH_GUIANA",
        ["PYF"] = "FRENCH_POLYNESIA", ["ATF"] = "FRENCH_SOUTHERN_TERRITORIES", ["GAB"] = "GABON", ["GMB"] = "GAMBIA",
        ["GEO"] = "GEORGIA", ["DEU"] = "GERMANY", ["D"] = "GERMANY", ["GHA"] = "GHANA", ["GIB"] = "GIBRALTAR",
        ["GRC"] = "GREECE", ["GRL"] = "GREENLAND", ["GRD"] = "GRENADA", ["GLP"] = "GUADELOUPE",
        ["GUM"] = "GUAM", ["GTM"] = "GUATEMALA", ["GGY"] = "GUERNSEY", ["GIN"] = "GUINEA",
        ["GNB"] = "GUINEA_BISSAU", ["GUY"] = "GUYANA", ["HTI"] = "HAITI",
        ["HMD"] = "HEARD_ISLAND_AND_MCDONALD_ISLANDS", ["HND"] = "HONDURAS", ["HKG"] = "HONG_KONG",
        ["HUN"] = "HUNGARY", ["ISL"] = "ICELAND", ["IND"] = "INDIA", ["IDN"] = "INDONESIA",
        ["IRN"] = "IRAN", ["IRQ"] = "IRAQ", ["IRL"] = "IRELAND", ["ISR"] = "ISRAEL", ["ITA"] = "ITALY",
        ["JAM"] = "JAMAICA", ["JPN"] = "JAPAN", ["JEY"] = "JERSEY", ["JOR"] = "JORDAN",
        ["KAZ"] = "KAZAKHSTAN", ["KEN"] = "KENYA", ["KIR"] = "KIRIBATI", ["PRK"] = "NORTH_KOREA",
        ["KOR"] = "SOUTH_KOREA", ["KWT"] = "KUWAIT", ["KGZ"] = "KYRGYZSTAN",
        ["LAO"] = "LAO_PEOPLES_DEMOCRATIC_REPUBLIC", ["LVA"] = "LATVIA", ["LBN"] = "LEBANON",
        ["LSO"] = "LESOTHO", ["LBR"] = "LIBERIA", ["LBY"] = "LIBYA", ["LIE"] = "LIECHTENSTEIN",
        ["LTU"] = "LITHUANIA", ["LUX"] = "LUXEMBOURG", ["MAC"] = "MACAO", ["MKD"] = "MACEDONIA",
        ["MDG"] = "MADAGASCAR", ["MWI"] = "MALAWI", ["MYS"] = "MALAYSIA", ["MDV"] = "MALDIVES",
        ["MLI"] = "MALI", ["MLT"] = "MALTA", ["MHL"] = "MARSHALL_ISLANDS", ["MTQ"] = "MARTINIQUE",
        ["MRT"] = "MAURITANIA", ["MUS"] = "MAURITIUS", ["MYT"] = "MAYOTTE", ["MEX"] = "MEXICO",
        ["FSM"] = "MICRONESIA", ["MDA"] = "MOLDOVA", ["MCO"] = "MONACO", ["MNG"] = "MONGOLIA",
        ["MSR"] = "MONTSERRAT", ["MAR"] = "MOROCCO", ["MOZ"] = "MOZAMBIQUE", ["MMR"] = "MYANMAR",
        ["NAM"] = "NAMIBIA", ["NRU"] = "NAURU", ["NPL"] = "NEPAL", ["NLD"] = "NETHERLANDS",
        ["ANT"] = "NETHERLANDS_ANTILLES", ["NCL"] = "NEW_CALEDONIA", ["NZL"] = "NEW_ZEALAND",
        ["NIC"] = "NICARAGUA", ["NER"] = "NIGER", ["NGA"] = "NIGERIA", ["NIU"] = "NIUE",
        ["NFK"] = "NORFOLK_ISLAND", ["MNP"] = "NORTHERN_MARIANA_ISLANDS", ["NOR"] = "NORWAY",
        ["OMN"] = "OMAN", ["PAK"] = "PAKISTAN", ["PLW"] = "PALAU", ["PSE"] = "PALESTINIAN_TERRITORIES",
        ["PAN"] = "PANAMA", ["PNG"] = "PAPUA_NEW_GUINEA", ["PRY"] = "PARAGUAY", ["PER"] = "PERU",
        ["PHL"] = "PHILIPPINES", ["PCN"] = "PITCAIRN", ["POL"] = "POLAND", ["PRT"] = "PORTUGAL",
        ["PRI"] = "PUERTO_RICO", ["QAT"] = "QATAR", ["XKX"] = "REPUBLIC_OF_KOSOVO", ["RKS"] = "REPUBLIC_OF_KOSOVO",
        ["REU"] = "RÉUNION", ["ROU"] = "ROMANIA", ["RUS"] = "RUSSIAN_FEDERATION", ["RWA"] = "RWANDA",
        ["SHN"] = "SAINT_HELENA", ["KNA"] = "SAINT_KITTS_AND_NEVIS", ["LCA"] = "SAINT_LUCIA",
        ["SPM"] = "SAINT_PIERRE_AND_MIQUELON", ["VCT"] = "SAINT_VINCENT_AND_THE_GRENADINES",
        ["WSM"] = "SAMOA", ["SMR"] = "SAN_MARINO", ["STP"] = "SAO_TOME_AND_PRINCIPE", ["SAU"] = "SAUDI_ARABIA",
        ["SEN"] = "SENEGAL", ["SRB"] = "SERBIA_AND_MONTENEGRO", ["MNE"] = "SERBIA_AND_MONTENEGRO",
        ["SYC"] = "SEYCHELLES", ["SLE"] = "SIERRA_LEONE", ["SGP"] = "SINGAPORE", ["SVK"] = "SLOVAKIA",
        ["SVN"] = "SLOVENIA", ["SLB"] = "SOLOMON_ISLANDS", ["SOM"] = "SOMALIA", ["ZAF"] = "SOUTH_AFRICA",
        ["SGS"] = "SOUTH_GEORGIA_AND_THE_SOUTH_SANDWICH_ISLANDS", ["ESP"] = "SPAIN", ["LKA"] = "SRI_LANKA",
        ["SDN"] = "SUDAN", ["SUR"] = "SURINAME", ["SJM"] = "SVALBARD_AND_JAN_MAYEN", ["SWZ"] = "SWAZILAND",
        ["SWE"] = "SWEDEN", ["CHE"] = "SWITZERLAND", ["SYR"] = "SYRIAN_ARAB_REPUBLIC", ["TWN"] = "TAIWAN",
        ["TJK"] = "TAJIKISTAN", ["TZA"] = "TANZANIA", ["THA"] = "THAILAND", ["TLS"] = "TIMOR_LESTE",
        ["TGO"] = "TOGO", ["TKL"] = "TOKELAU", ["TON"] = "TONGA", ["TTO"] = "TRINIDAD_AND_TOBAGO",
        ["TUN"] = "TUNISIA", ["TKM"] = "TURKMENISTAN", ["TCA"] = "TURKS_AND_CAICOS_ISLANDS", ["TUV"] = "TUVALU",
        ["UGA"] = "UGANDA", ["UKR"] = "UKRAINE", ["ARE"] = "UNITED_ARAB_EMIRATES", ["GBR"] = "UNITED_KINGDOM",
        ["USA"] = "UNITED_STATES", ["UMI"] = "UNITED_STATES_MINOR_OUTLYING_ISLANDS", ["URY"] = "URUGUAY",
        ["UZB"] = "UZBEKISTAN", ["VUT"] = "VANUATU", ["VAT"] = "VATICAN_CITY", ["VEN"] = "VENEZUELA",
        ["VNM"] = "VIET_NAM", ["VGB"] = "VIRGIN_ISLANDS_BRITISH", ["VIR"] = "VIRGIN_ISLANDS_US",
        ["WLF"] = "WALLIS_AND_FUTUNA", ["ESH"] = "WESTERN_SAHARA", ["YEM"] = "YEMEN", ["ZMB"] = "ZAMBIA",
        ["ZWE"] = "ZIMBABWE",
    };
}
