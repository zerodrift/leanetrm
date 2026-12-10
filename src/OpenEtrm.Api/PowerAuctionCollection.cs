using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Npgsql;
using OpenEtrm.MarketData;

namespace OpenEtrm.Api;

// Explicit public result locations. ErcotDocumentDownload holds {documentId}; PjmAnnualRoundResults holds
// {planningYears} (such as 2026-2027) and {round}.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AuctionCollectionSettings(string ErcotMonthlyDocumentList,string ErcotDocumentDownload,string PjmAnnualRoundResults,
    int MaximumDocumentMegabytes,int MaximumDocumentsPerRun);

// Finds newly published auction result documents for the worker's operator-provisioned feeds and
// records each one, its auction and its clearing prices, through power_data.record_auction_document.
public static partial class PowerAuctionCollection
{
    // Auction names the auction a document belongs to; Probe marks a location that may not be published yet.
    public sealed record Candidate(string Key,string Auction,Uri Url,DateTimeOffset? PublishedAt,bool Probe,Func<byte[],AuctionResultDocument> Parse);

    // True when every attempted document was recorded or is not yet published.
    public static async Task<bool> Run(NpgsqlConnection connection,HttpClient http,AuctionCollectionSettings settings,DateTimeOffset now,int timeoutSeconds)
    {
        Validate(settings);
        JsonElement feeds;
        await using(var command=ScheduleStore.Command(connection,"SELECT power_data.auction_feed_config()::text"))
            feeds=JsonDocument.Parse((string)(await command.ExecuteScalarAsync())!).RootElement.Clone();
        // Only recorded documents use the run's budget, so refused documents cannot hold back newer
        // ones; downloads are capped separately. After a failure, later documents of the same auction
        // wait, so its documents are always recorded in publication order.
        var succeeded=true;var budget=settings.MaximumDocumentsPerRun;var downloads=4*settings.MaximumDocumentsPerRun;
        foreach(var feed in feeds.EnumerateArray())
        {
            var name=feed.GetProperty("feed").GetString()!;var id=feed.GetProperty("id").GetGuid();
            var recorded=feed.GetProperty("recordedDocuments").EnumerateArray().Select(d=>d.GetString()!).ToHashSet(StringComparer.Ordinal);
            IReadOnlyList<Candidate> candidates;
            try
            {
                using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
                candidates=name switch
                {
                    "ercot_monthly_crr"=>await ErcotCandidates(http,settings,timeout.Token),
                    "pjm_annual_ftr"=>PjmCandidates(settings,now),
                    _=>throw new MarketDataException("auction_collection","The auction feed is not supported."),
                };
            }
            catch(Exception e) when(Expected(e))
            {
                succeeded=false;Console.WriteLine($"AUCTION_FAILED {name} discovery {Code(e)}");continue;
            }
            var blocked=new HashSet<string>(StringComparer.Ordinal);
            foreach(var candidate in candidates.Where(c=>!recorded.Contains(c.Key)))
            {
                if(blocked.Contains(candidate.Auction)){Console.WriteLine($"AUCTION_DEFERRED {name} {candidate.Key}");continue;}
                if(budget==0||downloads==0){Console.WriteLine($"AUCTION_DEFERRED {name} {candidate.Key}");continue;}
                try
                {
                    using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
                    downloads--;
                    var download=await Download(http,candidate.Url,settings.MaximumDocumentMegabytes*1024L*1024,timeout.Token,candidate.Probe);
                    if(download is null){Console.WriteLine($"AUCTION_NOT_PUBLISHED {name} {candidate.Key}");blocked.Add(candidate.Auction);continue;}
                    var knownAt=candidate.PublishedAt??download.Value.LastModified
                        ??throw new MarketDataException("auction_collection","The published document carries no publication time.");
                    var document=candidate.Parse(download.Value.Bytes);
                    var summary=await Record(connection,id,candidate.Key,download.Value.Bytes,knownAt,document,timeout.Token);
                    budget--;
                    Console.WriteLine($"AUCTION_RECORDED {name} {candidate.Key} {summary} conflictingOptionPaths={document.ConflictingOptionPaths}");
                }
                catch(Exception e) when(Expected(e))
                {
                    succeeded=false;blocked.Add(candidate.Auction);Console.WriteLine($"AUCTION_FAILED {name} {candidate.Key} {Code(e)}");
                }
            }
        }
        return succeeded;
    }

    static bool Expected(Exception e)=>e is MarketDataException or HttpRequestException or JsonException or OperationCanceledException
        or NpgsqlException or InvalidOperationException or FormatException or KeyNotFoundException
        or System.Xml.XmlException or InvalidDataException or IOException or ArgumentException;
    static string Code(Exception e)=>e switch
    {
        MarketDataException market=>market.Code,
        PostgresException database=>database.MessageText is var text&&SafeCode().IsMatch(text)?text:"auction_database",
        OperationCanceledException=>"auction_timeout",
        _=>"auction_failed",
    };

    public static void Validate(AuctionCollectionSettings settings)
    {
        Https(settings.ErcotMonthlyDocumentList,"www.ercot.com");
        Https(settings.ErcotDocumentDownload.Replace("{documentId}","1",StringComparison.Ordinal),"www.ercot.com");
        Https(settings.PjmAnnualRoundResults.Replace("{planningYears}","2026-2027",StringComparison.Ordinal).Replace("{round}","1",StringComparison.Ordinal),"www.pjm.com");
        if(!settings.ErcotDocumentDownload.Contains("{documentId}",StringComparison.Ordinal)
            ||!settings.PjmAnnualRoundResults.Contains("{planningYears}",StringComparison.Ordinal)||!settings.PjmAnnualRoundResults.Contains("{round}",StringComparison.Ordinal)
            ||settings.MaximumDocumentMegabytes is <1 or >200||settings.MaximumDocumentsPerRun is <1 or >20)
            throw new InvalidOperationException("Explicit bounded auction collection settings are required.");
    }
    static Uri Https(string text,string host)=>
        Uri.TryCreate(text,UriKind.Absolute,out var uri)&&uri.Scheme=="https"&&uri.UserInfo==""&&uri.Fragment==""&&uri.IdnHost==host&&uri.IsDefaultPort
            ?uri:throw new InvalidOperationException($"An explicit HTTPS location on {host} is required for auction results.");

    // Rounds 1 to 4 of the current planning year (June to May), and from March, when its annual
    // auction rounds run, those of the next one.
    public static IReadOnlyList<Candidate> PjmCandidates(AuctionCollectionSettings settings,DateTimeOffset now)
    {
        var month=now.UtcDateTime.Month;
        var current=month>=6?now.UtcDateTime.Year:now.UtcDateTime.Year-1;
        var result=new List<Candidate>();
        foreach(var start in (month is >=3 and <=5)?new[]{current,current+1}:[current])
            for(var round=1;round<=4;round++)
            {
                var years=$"{start}-{start+1}";var selected=round;var year=start;
                var url=Https(settings.PjmAnnualRoundResults.Replace("{planningYears}",years,StringComparison.Ordinal)
                    .Replace("{round}",round.ToString(CultureInfo.InvariantCulture),StringComparison.Ordinal),"www.pjm.com");
                result.Add(new($"PJM-ANNUAL-{years}-R{round}",$"PJM-ANNUAL-{years}-R{round}",url,null,true,bytes=>IsoAuctionResultFiles.PjmAnnual(bytes,year,selected)));
            }
        return result;
    }

    // Every listed monthly CRR auction results archive, oldest publication first.
    public static async Task<IReadOnlyList<Candidate>> ErcotCandidates(HttpClient http,AuctionCollectionSettings settings,CancellationToken ct)
    {
        var listing=await Download(http,Https(settings.ErcotMonthlyDocumentList,"www.ercot.com"),16L*1024*1024,ct,false)
            ??throw new MarketDataException("auction_collection","The ERCOT document list is not available.");
        return ErcotListing(listing.Bytes,settings);
    }
    public static IReadOnlyList<Candidate> ErcotListing(byte[] listing,AuctionCollectionSettings settings)
    {
        using var json=JsonDocument.Parse(listing);
        var result=new List<Candidate>();
        foreach(var entry in json.RootElement.GetProperty("ListDocsByRptTypeRes").GetProperty("DocumentList").EnumerateArray())
        {
            var document=entry.GetProperty("Document");
            var name=document.GetProperty("ConstructedName").GetString()!;
            var match=ErcotMonthlyName().Match(name);
            if(!match.Success)continue;
            var id=document.GetProperty("DocID").ValueKind==JsonValueKind.Number?document.GetProperty("DocID").GetInt64().ToString(CultureInfo.InvariantCulture):document.GetProperty("DocID").GetString()!;
            var published=document.GetProperty("PublishDate").GetString()!;
            if(!DigitsOnly().IsMatch(id)||!OffsetTime().IsMatch(published)||!Months.Contains(match.Groups[1].Value))
                throw new MarketDataException("auction_collection","An ERCOT document listing entry has an unsupported identity or publication time.");
            var month=Array.IndexOf(Months,match.Groups[1].Value)+1;var year=int.Parse(match.Groups[2].Value,CultureInfo.InvariantCulture);
            result.Add(new(name,$"ERCOT-MONTHLY-{year:D4}-{month:D2}",Https(settings.ErcotDocumentDownload.Replace("{documentId}",id,StringComparison.Ordinal),"www.ercot.com"),
                DateTimeOffset.Parse(published,CultureInfo.InvariantCulture,DateTimeStyles.None),false,bytes=>IsoAuctionResultFiles.ErcotMonthly(bytes,year,month)));
        }
        return result.OrderBy(c=>c.PublishedAt).ThenBy(c=>c.Key,StringComparer.Ordinal).ToList();
    }

    // For a probe, null when the provider answers that the document does not exist yet: a 404, or
    // its "page not found" web page in place of a document. Anything else must download.
    static async Task<(byte[] Bytes,DateTimeOffset? LastModified)?> Download(HttpClient http,Uri url,long limit,CancellationToken ct,bool probe)
    {
        using var request=new HttpRequestMessage(HttpMethod.Get,url);
        using var response=await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,ct);
        if(probe&&(response.StatusCode==HttpStatusCode.NotFound||response.IsSuccessStatusCode&&response.Content.Headers.ContentType?.MediaType=="text/html"))return null;
        if(!response.IsSuccessStatusCode)throw new HttpRequestException($"The provider answered {(int)response.StatusCode}.",null,response.StatusCode);
        if(response.Content.Headers.ContentLength>limit)throw new MarketDataException("auction_collection","The published document exceeds the configured size.");
        await using var stream=await response.Content.ReadAsStreamAsync(ct);
        using var buffer=new MemoryStream();var chunk=new byte[81920];int read;
        while((read=await stream.ReadAsync(chunk,ct))>0)
        {
            if(buffer.Length+read>limit)throw new MarketDataException("auction_collection","The published document exceeds the configured size.");
            buffer.Write(chunk,0,read);
        }
        return (buffer.ToArray(),response.Content.Headers.LastModified);
    }

    static async Task<string> Record(NpgsqlConnection connection,Guid feed,string key,byte[] bytes,DateTimeOffset knownAt,AuctionResultDocument document,CancellationToken ct)
    {
        var body=JsonSerializer.Serialize(new
        {
            documentKey=key,documentSha256=Convert.ToHexStringLower(SHA256.HashData(bytes)),
            auctionCode=document.AuctionCode,roundNumber=document.RoundNumber,
            deliveryFrom=document.DeliveryFrom.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture),
            deliveryTo=document.DeliveryTo.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture),
            clearingKnownAtUtc=knownAt.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'",CultureInfo.InvariantCulture),
            nodal=document.Nodal.Select(p=>new{tou=p.Tou,node=p.Node,price=p.Price}),
            options=document.Options.Select(p=>new{tou=p.Tou,source=p.Source,sink=p.Sink,price=p.Price}),
        });
        await using var command=ScheduleStore.Command(connection,"SELECT power_data.record_auction_document($1,$2::jsonb)::text",feed,body);
        command.CommandTimeout=600;
        using var summary=JsonDocument.Parse((string)(await command.ExecuteScalarAsync(ct))!);
        var s=summary.RootElement;
        return string.Join(' ',new[]{"auctionCode","roundNumber","recordedNodalPrices","recordedOptionPrices","unchangedPrices","unmatchedNodalRows","unmatchedOptionRows"}
            .Select(k=>$"{k}={s.GetProperty(k)}"));
    }

    static readonly string[] Months=["JAN","FEB","MAR","APR","MAY","JUN","JUL","AUG","SEP","OCT","NOV","DEC"];
    [GeneratedRegex(@"^rpt\.00011201\.[0-9]+\.[0-9]+\.[0-9]+\.([A-Z]{3})([0-9]{4})MonthlyCRRAuctionResults(?:\.zip)?$")]
    private static partial Regex ErcotMonthlyName();
    [GeneratedRegex("^[0-9]{1,18}$")]
    private static partial Regex DigitsOnly();
    [GeneratedRegex(@"^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(\.[0-9]+)?(Z|[+-][0-9]{2}:[0-9]{2})$")]
    private static partial Regex OffsetTime();
    [GeneratedRegex("^[a-z_]{1,64}$")]
    private static partial Regex SafeCode();
}
