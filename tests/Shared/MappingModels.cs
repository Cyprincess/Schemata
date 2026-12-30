using System.Collections.Generic;

namespace Schemata.Mapping.TestSupport;

public sealed class SourceAddress
{
    public string? City { get; set; }

    public string? Zip { get; set; }
}

public sealed class DestinationAddress
{
    public string? City { get; set; }

    public string? Zip { get; set; }
}

public class Destination
{
    public string? DisplayName { get; set; }

    public int Age { get; set; }

    public int Grade { get; set; }

    public string? Sex { get; set; }

    public string? Nickname { get; set; } = "unset";

    public DestinationProfile? Profile { get; set; }

    public string? Title { get; set; }

    public DestinationAddress? Address { get; set; }

    public DestinationSettings? Settings { get; set; }

    public List<string>? Tags { get; set; }
}

public sealed class DestinationProfile
{
    public string? DisplayName { get; set; } = "unset";

    public string? Bio { get; set; }

    public string? Locale { get; set; }
}

public sealed class SourceSettings
{
    public bool Enabled { get; set; }

    public int Level { get; set; }
}

public sealed class DestinationSettings
{
    public bool Enabled { get; set; }

    public int Level { get; set; }
}

public enum Sex { Male, Female }

public class Source
{
    public string? Name { get; set; }

    public int Age { get; set; }

    public int Grade { get; set; }

    public Sex? Sex { get; set; }

    public string? Nickname { get; set; }

    public SourceProfile? Profile { get; set; }

    public SourceAddress? Address { get; set; }

    public SourceSettings? Settings { get; set; }

    public List<string>? Tags { get; set; }
}

public sealed class SourceProfile
{
    public string? DisplayName { get; set; }

    public string? Bio { get; set; }

    public string? Locale { get; set; }
}
