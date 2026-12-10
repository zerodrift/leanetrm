using System.Globalization;
using System.IO.Compression;
using System.Xml;
using OpenEtrm.MarketData;

namespace OpenEtrm.Api;

public sealed record AuctionNodalPrice(string Tou,string Node,string Price);
public sealed record AuctionOptionPrice(string Tou,string Source,string Sink,string Price);
// One published auction result document as the collector records it: provider TOU labels and node
// identities, prices as exact decimal text in the application's path convention (sink minus source).
public sealed record AuctionResultDocument(string AuctionCode,int RoundNumber,DateOnly DeliveryFrom,DateOnly DeliveryTo,
    IReadOnlyList<AuctionNodalPrice> Nodal,IReadOnlyList<AuctionOptionPrice> Options,int ConflictingOptionPaths);

// Strict readers for the public PJM annual FTR round results workbook and the ERCOT monthly CRR
// auction results archive. Any change of layout is refused rather than interpreted.
public static class IsoAuctionResultFiles
{
    const long MaximumEntryBytes=512L*1024*1024;
    // ERCOT rounds each published price to six decimals, so a path and its two points may differ by one unit.
    const decimal PublishedRounding=0.000001m;

    // PJM annual FTR auction round results (.xlsx). Obligation nodal prices and option path prices
    // are $/MW for the planning period; an obligation path clears at sink minus source.
    public static AuctionResultDocument PjmAnnual(byte[] workbook,int planningYearStart,int round)
    {
        if(planningYearStart is <2000 or >2099||round is <1 or >4)throw Error("The PJM annual auction round is outside the supported range.");
        using var zip=Open(workbook);
        var sheets=Sheets(zip);
        var strings=SharedStrings(zip);
        var nodal=new List<AuctionNodalPrice>();var options=new List<AuctionOptionPrice>();
        var nodalRows=Rows(zip,Sheet(sheets,"Obligation Nodal Prices RD "+round),strings).ToList();
        if(nodalRows.Count<3||!Header(nodalRows[0],"Node","PNODEID","Period Type")||nodalRows[1].Take(3).Any(c=>c!=""))
            throw Error("The PJM obligation nodal price sheet has an unsupported layout.");
        var nodalTou=Labels(nodalRows[0],nodalRows[1],3,"LMP");
        foreach(var row in nodalRows.Skip(2))
        {
            if(row.Length!=3+nodalTou.Length||row[2]!="All")throw Error("A PJM obligation nodal price row has an unsupported layout.");
            var node=NodeId(row[1]);
            for(var i=0;i<nodalTou.Length;i++)nodal.Add(new(nodalTou[i],node,Number(row[3+i])));
        }
        var optionRows=Rows(zip,Sheet(sheets,"Option Path Prices RD "+round),strings).ToList();
        if(optionRows.Count<4||optionRows[0].Take(4).Any(c=>c!="")||!Header(optionRows[1],"Source Node","Source","Sink Node","Sink")
            ||!Header(optionRows[2],"","PNODEID","","PNODEID"))throw Error("The PJM option path price sheet has an unsupported layout.");
        var optionTou=Labels(optionRows[1],optionRows[2],4,"Option MCP");
        if(optionRows[0].Length!=optionRows[2].Length||optionRows[0].Skip(4).Any(c=>c!="All"))throw Error("The PJM option path price sheet has an unsupported period.");
        foreach(var row in optionRows.Skip(3))
        {
            if(row.Length!=4+optionTou.Length)throw Error("A PJM option path price row has an unsupported layout.");
            var source=NodeId(row[1]);var sink=NodeId(row[3]);
            for(var i=0;i<optionTou.Length;i++)options.Add(new(optionTou[i],source,sink,Number(row[4+i])));
        }
        var from=new DateOnly(planningYearStart,6,1);
        return new($"PJM-ANNUAL-{planningYearStart}-{planningYearStart+1}",round,from,from.AddYears(1),nodal,options,0);
    }

    // ERCOT monthly CRR auction results (.zip). Source and sink shadow prices are $/MWh with an
    // obligation path clearing at source minus sink, so nodal prices are negated into the
    // application's sink-minus-source convention; every awarded time-of-use obligation must clear at
    // that difference within the published rounding, or the archive is refused. Option path prices come from the awarded
    // time-of-use options; a path whose awards disagree on price is counted and left out. Awards of
    // 24-hour bids clear as one bundle and are not per time-of-use prices.
    public static AuctionResultDocument ErcotMonthly(byte[] archive,int year,int month)
    {
        if(year is <2000 or >2099||month is <1 or >12)throw Error("The ERCOT auction month is outside the supported range.");
        var from=new DateOnly(year,month,1);
        var period=from.ToString("MMM_yyyy",CultureInfo.InvariantCulture).ToUpperInvariant();
        using var zip=Open(archive);
        var nodal=new List<AuctionNodalPrice>();var points=new Dictionary<(string Tou,string Point),decimal>();
        using(var reader=Csv(zip,"Common_SourceAndSinkShadowPrices_",["SourceSink","CalendarPeriod","TimeOfUse","ShadowPricePerMWH"]))
            for(var row=reader.Next();row is not null;row=reader.Next())
            {
                if(row[1]!=period)throw Error("The ERCOT shadow prices are for another calendar period.");
                var price=-CsvPrice(row[3]);
                if(!points.TryAdd((row[2],Text(row[0])),price))throw Error("The ERCOT shadow prices repeat a settlement point.");
                nodal.Add(new(row[2],row[0],Exact(price)));
            }
        var paths=new Dictionary<(string Tou,string Source,string Sink),HashSet<string>>();
        var first=from.ToString("MM/dd/yyyy",CultureInfo.InvariantCulture);var last=from.AddMonths(1).AddDays(-1).ToString("MM/dd/yyyy",CultureInfo.InvariantCulture);
        using(var reader=Csv(zip,"Common_MarketResults_",["CRR_ID","OriginalCRR_ID","AccountHolder","HedgeType","BidType","CRRType","Source","Sink","StartDate","EndDate","TimeOfUse","Bid24Hour","MW","ShadowPricePerMWH"]))
            for(var row=reader.Next();row is not null;row=reader.Next())
            {
                if(row[8]!=first||row[9]!=last)throw Error("An ERCOT market result is for another delivery period.");
                if(row[11] is not("Yes" or "No")||row[3] is not("OBL" or "OPT"))throw Error("An ERCOT market result has an unsupported hedge or bid type.");
                if(row[11]=="Yes")continue;
                var key=(row[10],Text(row[6]),Text(row[7]));
                if(row[3]=="OBL")
                {
                    if(!points.TryGetValue((key.Item1,key.Item2),out var source)||!points.TryGetValue((key.Item1,key.Item3),out var sink)||Math.Abs(sink-source-CsvPrice(row[13]))>PublishedRounding)
                        throw Error("An ERCOT obligation award does not clear at the sink minus source shadow price.");
                    continue;
                }
                if(!paths.TryGetValue(key,out var prices))paths[key]=prices=[];
                prices.Add(Exact(CsvPrice(row[13])));
            }
        var options=paths.Where(p=>p.Value.Count==1).Select(p=>new AuctionOptionPrice(p.Key.Tou,p.Key.Source,p.Key.Sink,p.Value.Single())).ToList();
        return new($"ERCOT-MONTHLY-{year:D4}-{month:D2}",1,from,from.AddMonths(1),nodal,options,paths.Count-options.Count);
    }

    static ZipArchive Open(byte[] bytes)
    {
        try{return new ZipArchive(new MemoryStream(bytes,false),ZipArchiveMode.Read);}
        catch(InvalidDataException){throw Error("The published document is not a readable archive.");}
    }
    static Stream Entry(ZipArchiveEntry entry)
    {
        if(entry.Length>MaximumEntryBytes)throw Error("A published archive entry exceeds the supported size.");
        return entry.Open();
    }
    static XmlReader Xml(ZipArchive zip,string name)=>
        XmlReader.Create(Entry(zip.GetEntry(name)??throw Error("The PJM workbook is missing "+name+".")),
            new XmlReaderSettings{DtdProcessing=DtdProcessing.Prohibit,XmlResolver=null,IgnoreWhitespace=false,CloseInput=true});

    static readonly System.Xml.Linq.XNamespace Main="http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    static readonly System.Xml.Linq.XNamespace Relationships="http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    static readonly System.Xml.Linq.XNamespace Package="http://schemas.openxmlformats.org/package/2006/relationships";

    // Each named element of a part, read one at a time so a large sheet is never loaded whole.
    static IEnumerable<System.Xml.Linq.XElement> Elements(ZipArchive zip,string part,System.Xml.Linq.XName name)
    {
        using var reader=Xml(zip,part);
        reader.MoveToContent();
        while(!reader.EOF)
        {
            if(reader.NodeType==XmlNodeType.Element&&reader.LocalName==name.LocalName&&reader.NamespaceURI==name.NamespaceName)
                yield return (System.Xml.Linq.XElement)System.Xml.Linq.XNode.ReadFrom(reader);
            else reader.Read();
        }
    }
    static Dictionary<string,string> Sheets(ZipArchive zip)
    {
        var targets=new Dictionary<string,string>();
        foreach(var rel in Elements(zip,"xl/_rels/workbook.xml.rels",Package+"Relationship"))
        {
            var target=(string?)rel.Attribute("Target")??throw Error("A PJM workbook relationship has no target.");
            if(!targets.TryAdd((string?)rel.Attribute("Id")??"",target.StartsWith('/')?target[1..]:"xl/"+target))throw Error("The PJM workbook repeats a relationship.");
        }
        var sheets=new Dictionary<string,string>();
        foreach(var sheet in Elements(zip,"xl/workbook.xml",Main+"sheet"))
            if(!targets.TryGetValue((string?)sheet.Attribute(Relationships+"id")??"",out var part)||!sheets.TryAdd((string?)sheet.Attribute("name")??"",part))
                throw Error("A PJM workbook sheet has no single part.");
        return sheets;
    }
    static string Sheet(Dictionary<string,string> sheets,string name)=>
        sheets.TryGetValue(name,out var part)?part:throw Error($"The PJM workbook has no \"{name}\" sheet.");
    static List<string> SharedStrings(ZipArchive zip)=>
        zip.GetEntry("xl/sharedStrings.xml") is null?[]:Elements(zip,"xl/sharedStrings.xml",Main+"si").Select(InlineText).ToList();
    // Text runs of a shared or inline string, without phonetic guides.
    static string InlineText(System.Xml.Linq.XElement element)=>
        string.Concat(element.Descendants(Main+"t").Where(t=>t.Parent?.Name!=Main+"rPh").Select(t=>t.Value));
    // Rows as dense cell text arrays; a missing cell before the last one is empty text.
    static IEnumerable<string[]> Rows(ZipArchive zip,string part,List<string> strings)
    {
        foreach(var row in Elements(zip,part,Main+"row"))
        {
            var cells=new List<string>();
            foreach(var cell in row.Elements(Main+"c"))
            {
                var column=Column((string?)cell.Attribute("r"));
                if(column<cells.Count)throw Error("A PJM workbook row repeats a cell.");
                while(cells.Count<column)cells.Add("");
                cells.Add(Cell(cell,strings));
            }
            yield return cells.ToArray();
        }
    }
    static int Column(string? reference)
    {
        var column=0;var letters=0;
        foreach(var c in reference??throw Error("A PJM workbook cell has no reference."))
        {
            if(c is <'A' or >'Z')break;
            column=column*26+(c-'A'+1);letters++;
        }
        if(letters is <1 or >3)throw Error("A PJM workbook cell has an unsupported reference.");
        return column-1;
    }
    static string Cell(System.Xml.Linq.XElement cell,List<string> strings)
    {
        if(cell.Element(Main+"f") is not null)throw Error("A PJM workbook cell holds a formula.");
        var value=(string?)cell.Element(Main+"v");
        return (string?)cell.Attribute("t") switch
        {
            "s"=>int.TryParse(value,NumberStyles.None,CultureInfo.InvariantCulture,out var i)&&i<strings.Count?strings[i]:throw Error("A PJM workbook cell names a missing shared string."),
            "inlineStr"=>cell.Element(Main+"is") is {} inline?InlineText(inline):"",
            null or "n" or "str"=>value??"",
            _=>throw Error("A PJM workbook cell has an unsupported type."),
        };
    }
    static bool Header(string[] row,params string[] expected)=>row.Length>=expected.Length&&expected.Select((e,i)=>row[i]==e).All(x=>x);
    // Time-of-use labels of the price columns from the given start, each under the expected group heading.
    static string[] Labels(string[] group,string[] labels,int start,string expected)
    {
        var result=labels.Skip(start).ToArray();
        if(group.Length!=labels.Length||result.Length==0||group.Skip(start).Any(g=>g!=expected)
            ||result.Any(l=>l.Trim()!=l||l.Length is <1 or >40)||result.Distinct().Count()!=result.Length)
            throw Error("A PJM price sheet has unsupported time-of-use columns.");
        return result;
    }
    static string NodeId(string text)
    {
        if(!decimal.TryParse(text,NumberStyles.AllowDecimalPoint|NumberStyles.AllowExponent,CultureInfo.InvariantCulture,out var id)||id!=decimal.Truncate(id)||id is <1m or >9_999_999_999m)
            throw Error("A PJM pricing node identity is not a positive whole number.");
        return ((long)id).ToString(CultureInfo.InvariantCulture);
    }
    // Workbook numbers are binary64: the shortest text that round-trips is the published value.
    static string Number(string text)
    {
        if(text.Length is 0 or >40||!double.TryParse(text,NumberStyles.AllowLeadingSign|NumberStyles.AllowDecimalPoint|NumberStyles.AllowExponent,CultureInfo.InvariantCulture,out var value)
            ||!double.IsFinite(value)||Math.Abs(value)>=1e9)throw Error("A published clearing price is not a supported number.");
        var exact=decimal.Parse(value.ToString("R",CultureInfo.InvariantCulture),NumberStyles.Float,CultureInfo.InvariantCulture);
        return Exact(exact);
    }
    // CSV prices are exact decimal text.
    static decimal CsvPrice(string text)
    {
        if(text.Length is 0 or >40||!decimal.TryParse(text,NumberStyles.AllowLeadingSign|NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out var value)||Math.Abs(value)>=1e9m)
            throw Error("A published clearing price is not a supported number.");
        return value;
    }
    static string Exact(decimal value)
    {
        var text=(value==0?0m:value).ToString("0.############",CultureInfo.InvariantCulture);
        if(decimal.Parse(text,NumberStyles.AllowLeadingSign|NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture)!=value)
            throw Error("A published price has more than twelve decimal places.");
        return text;
    }
    static string Text(string value)=>value.Length is >=1 and <=80&&value.Trim()==value?value:throw Error("A published node identity is not supported.");

    sealed class CsvReader(StreamReader reader,int columns):IDisposable
    {
        public string[]? Next()
        {
            var line=reader.ReadLine();
            if(line is null)return null;
            if(line.Contains('"'))throw Error("A published CSV row uses quoting, which is not supported.");
            var fields=line.Split(',');
            if(fields.Length!=columns)throw Error("A published CSV row has an unsupported number of fields.");
            return fields;
        }
        public void Dispose()=>reader.Dispose();
    }
    static CsvReader Csv(ZipArchive zip,string prefix,string[] header)
    {
        var entries=zip.Entries.Where(e=>e.FullName.StartsWith(prefix,StringComparison.Ordinal)&&e.FullName.EndsWith(".csv",StringComparison.Ordinal)&&!e.FullName.Contains('/')).ToList();
        if(entries.Count!=1)throw Error($"The ERCOT archive has no single {prefix.TrimEnd('_')} file.");
        var reader=new StreamReader(Entry(entries[0]),new System.Text.UTF8Encoding(false,true));
        if(reader.ReadLine()?.TrimStart('﻿')!=string.Join(',',header)){reader.Dispose();throw Error($"The ERCOT {prefix.TrimEnd('_')} file has an unsupported header.");}
        return new CsvReader(reader,header.Length);
    }
    static MarketDataException Error(string message)=>new("auction_result_file",message);
}
