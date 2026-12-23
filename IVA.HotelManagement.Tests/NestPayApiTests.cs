using System.Globalization;
using System.Net;
using System.Xml.Linq;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Models;
using IVA.HotelManagement.Infrastructure.Services.NestPay;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Xunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace IVA.HotelManagement.Tests;

public sealed class NestPayApiTests
{
    internal static NestPaySettings Settings(bool api = true) { var s = NestPayTests.Settings(); if (api) { s.ApiUser = "synthetic-api-user"; s.ApiPassword = "synthetic-api-password"; } return s; }
    internal static PaymentRefundRequestDto Refund() => new() { ProviderOrderId = "order-1", ConversationId = "refund-id",
        ProviderPaymentId = "original-tx", Amount = 12.34m, Currency = "TRY" };
    internal static string Reply(string response = "Approved", string code = "00", string tx = "refund-tx") =>
        new XElement("CC5Response", new XElement("OrderId", "order-1"), new XElement("Response", response),
            new XElement("ProcReturnCode", code), new XElement("TransId", tx),
            new XElement("ErrMsg", "synthetic-api-password card data must never persist")).ToString();
    internal static string Status(string order = "order-1", decimal amount = 95.93m, string tx = "tx-1") =>
        new XElement("CC5Response", new XElement("OrderId", order), new XElement("Response", "Approved"),
            new XElement("ProcReturnCode", "00"), new XElement("TransId", tx), new XElement("Currency", "949"),
            new XElement("Extra", new XElement("ORD_ID", order), new XElement("TRANS_ID", tx),
                new XElement("PROC_RET_CD", "00"), new XElement("CHARGE_TYPE_CD", "S"), new XElement("TRANS_STAT", "C"),
                new XElement("ORIG_TRANS_AMT", (amount * 100).ToString("0", CultureInfo.InvariantCulture)),
                new XElement("CAPTURE_AMT", (amount * 100).ToString("0", CultureInfo.InvariantCulture)))).ToString();
    internal sealed class Bank : HttpMessageHandler, IHttpClientFactory
    {
        public Func<XElement, HttpResponseMessage> Respond = _ => new(HttpStatusCode.OK) { Content = new StringContent(Reply()) };
        public List<(Uri Url, XElement Xml)> Sent = [];
        public string? ClientName;
        public HttpClient CreateClient(string name) { ClientName = name; return new(this, false); }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            var text = await request.Content!.ReadAsStringAsync(cancellationToken);
            Assert.StartsWith("data=", text);
            var xml = XElement.Parse(WebUtility.UrlDecode(text[5..]));
            Sent.Add((request.RequestUri!, xml));
            return Respond(xml);
        }
        public NestPayApiClient Api() => new(this, NestPayTests.Catalog());
    }

    [Theory]
    [InlineData("Approved", "00", "tx", NestPayRefundOutcome.Success)]
    [InlineData("Declined", "05", "", NestPayRefundOutcome.Failed)]
    [InlineData("Error", "99", "", NestPayRefundOutcome.Failed)]
    [InlineData(null, "00", "tx", NestPayRefundOutcome.Unknown)]
    [InlineData("", "00", "tx", NestPayRefundOutcome.Unknown)]
    [InlineData("Approved", "05", "tx", NestPayRefundOutcome.Unknown)]
    [InlineData("Approved", "00", "", NestPayRefundOutcome.Unknown)]
    [InlineData("Approved", "00", "manual", NestPayRefundOutcome.Unknown)]
    [InlineData("Other", "00", "tx", NestPayRefundOutcome.Unknown)]
    public void RefundResponseMatrix(string? response, string? code, string? transaction, NestPayRefundOutcome expected) =>
        Assert.Equal(expected, NestPayRefundClassification.Classify(response, code, transaction));

    [Theory]
    [InlineData(false, "Credit")]
    [InlineData(true, "Void")]
    public async Task XmlUsesOriginalOrderAndEscapesSecretsAndInvariantAmount(bool cancel, string type)
    {
        using var bank = new Bank(); var settings = Settings(); settings.ApiUser = "synthetic<&user"; settings.ApiPassword = "secret<&\"";
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("tr-TR");
            var result = await bank.Api().RefundAsync(settings, Refund(), cancel);
            Assert.True(result.Success); Assert.False(result.OutcomeUnknown); Assert.Equal("refund-tx", result.ProviderReference);
            var sent = Assert.Single(bank.Sent); Assert.Equal("https://bank.example.test/api", sent.Url.AbsoluteUri);
            Assert.Equal(NestPayApiClient.ClientName, bank.ClientName);
            var xml = sent.Xml; Assert.Equal("CC5Request", xml.Name.LocalName);
            Assert.Equal(settings.ApiUser, xml.Element("Name")!.Value); Assert.Equal(settings.ApiPassword, xml.Element("Password")!.Value);
            Assert.Equal(settings.StoreNo, xml.Element("ClientId")!.Value); Assert.Equal("order-1", xml.Element("OrderId")!.Value);
            Assert.Equal(type, xml.Element("Type")!.Value); Assert.Equal("12.34", xml.Element("Total")!.Value);
            Assert.Equal("949", xml.Element("Currency")!.Value); Assert.Equal("original-tx", xml.Element("TransId")!.Value);
            Assert.DoesNotContain(settings.StoreKey, xml.ToString()); Assert.DoesNotContain("refund-id", xml.ToString());
            Assert.DoesNotContain("password", result.RawResponse); Assert.DoesNotContain("<", result.RawResponse);
            Assert.DoesNotContain("ErrMsg", result.RawResponse); Assert.DoesNotContain(settings.ApiPassword, result.RawResponse);
        }
        finally { CultureInfo.CurrentCulture = before; }
    }

    [Theory]
    [InlineData("timeout")]
    [InlineData("network")]
    [InlineData("500")]
    [InlineData("empty")]
    [InlineData("badxml")]
    [InlineData("xxe")]
    [InlineData("oversize")]
    [InlineData("stream-oversize")]
    [InlineData("duplicate")]
    [InlineData("nested")]
    [InlineData("missing-response")]
    [InlineData("wrong-order")]
    public async Task AmbiguousRefundNeverApprovesOrBecomesDefiniteFailure(string mode)
    {
        using var bank = new Bank();
        bank.Respond = _ => mode switch
        {
            "timeout" => throw new TaskCanceledException("synthetic-api-password"),
            "network" => throw new HttpRequestException("synthetic-api-password"),
            "500" => new(HttpStatusCode.InternalServerError) { Content = new StringContent(Reply()) },
            _ => new(HttpStatusCode.OK) { Content = mode == "stream-oversize"
                ? new StreamContent(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(new string('x', 65537))))
                : new StringContent(mode switch {
                    "empty" => "", "badxml" => "synthetic-api-password-not-xml",
                    "xxe" => "<!DOCTYPE CC5Response [<!ENTITY secret SYSTEM 'file:///no-access'>]><CC5Response><Response>&secret;</Response></CC5Response>",
                    "oversize" => new string('x', 65537),
                    "nested" => Reply().Replace("<Response>Approved</Response>", "<Response><Value>Approved</Value></Response>"),
                    "duplicate" => Reply().Replace("</CC5Response>", "<Response>Declined</Response></CC5Response>"),
                    "missing-response" => Reply().Replace("<Response>Approved</Response>", ""),
                    "wrong-order" => Reply().Replace("order-1", "another-order"), _ => throw new Exception()
                }) }
        };
        var result = await bank.Api().RefundAsync(Settings(), Refund(), false);
        Assert.False(result.Success); Assert.True(result.OutcomeUnknown);
        Assert.DoesNotContain("synthetic-api-password", result.RawResponse); Assert.DoesNotContain("<", result.RawResponse);
        Assert.Single(bank.Sent);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DefiniteRejectionCanRetryAndVoidNeverFallsBackToCredit(bool cancel)
    {
        using var bank = new Bank { Respond = _ => new(HttpStatusCode.OK) { Content = new StringContent(Reply("Declined", "05", "").Replace("synthetic-api-password card data must never persist", "Batch closed")) } };
        var result = await bank.Api().RefundAsync(Settings(), Refund(), cancel);
        Assert.False(result.Success); Assert.False(result.OutcomeUnknown);
        if (cancel) Assert.Equal("Gün sonu geçtiği için iptal edilemedi; iade (tam tutar) kullanın.", result.ErrorMessage);
        Assert.Single(bank.Sent);
    }

    [Theory]
    [InlineData("valid", true)]
    [InlineData("settled", true)]
    [InlineData("preauth", false)]
    [InlineData("refund", false)]
    [InlineData("pending", false)]
    [InlineData("currency", false)]
    [InlineData("missing-currency", false)]
    [InlineData("amount", false)]
    [InlineData("major-units", false)]
    [InlineData("order", false)]
    [InlineData("transaction", false)]
    [InlineData("decline", false)]
    [InlineData("empty", false)]
    public async Task StatusRequiresCapturedSaleIdentityCurrencyAndMinorUnitAmounts(string mode, bool expected)
    {
        using var bank = new Bank();
        var xml = XElement.Parse(Status()); var extra = xml.Element("Extra")!;
        switch (mode)
        {
            case "settled": extra.Element("TRANS_STAT")!.Value = "S"; break;
            case "preauth": extra.Element("TRANS_STAT")!.Value = "A"; break;
            case "refund": extra.Element("CHARGE_TYPE_CD")!.Value = "C"; break;
            case "pending": extra.Element("TRANS_STAT")!.Value = "PN"; break;
            case "currency": xml.Element("Currency")!.Value = "978"; break;
            case "missing-currency": xml.Element("Currency")!.Remove(); break;
            case "amount": extra.Element("ORIG_TRANS_AMT")!.Value = "9999"; break;
            case "major-units": extra.Element("CAPTURE_AMT")!.Value = "95.93"; break;
            case "order": extra.Element("ORD_ID")!.Value = "other-order"; break;
            case "transaction": extra.Element("TRANS_ID")!.Value = "another-tx"; break;
            case "decline": xml.Element("Response")!.Value = "Declined"; break;
        }
        bank.Respond = _ => new(HttpStatusCode.OK) { Content = new StringContent(mode == "empty" ? "" : xml.ToString()) };
        var result = await bank.Api().QueryAsync(Settings(), new Uri("https://attacker.example.test"), "order-1");
        Assert.Equal(expected, result.Success); Assert.Equal(expected, result.SignatureVerified);
        if (expected) { Assert.Equal(95.93m, result.PaidAmount); Assert.Equal("TRY", result.Currency); Assert.Equal("tx-1", result.ProviderTransactionId); }
        var sent = Assert.Single(bank.Sent);
        Assert.Equal("https://bank.example.test/api", sent.Url.AbsoluteUri);
        Assert.Equal("QUERY", sent.Xml.Element("Extra")!.Element("ORDERSTATUS")!.Value); Assert.Null(sent.Xml.Element("Type"));
        Assert.DoesNotContain("Password", result.RawResponse); Assert.DoesNotContain("<", result.RawResponse);
    }

    [Theory]
    [InlineData("live", true, true, true, true)]
    [InlineData("live", false, true, true, false)]
    [InlineData("live", true, false, true, false)]
    [InlineData("live", true, true, false, false)]
    [InlineData("sandbox", false, false, true, true)]
    public void LiveGateRequiresExplicitEnvironmentApiAndVerifiedEndpoints(string environment, bool api, bool verified, bool endpoints, bool expected)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
            ["NestPay:Banks:isbank:Verified"] = verified.ToString(),
            ["NestPay:Banks:isbank:LiveGateway"] = endpoints ? "https://bank.example.test/3d" : "https://TEYIT_EDILECEK.example/3d",
            ["NestPay:Banks:isbank:LiveApi"] = "https://bank.example.test/api",
            ["NestPay:Banks:isbank:TestGateway"] = "https://bank.example.test/3d"
        }).Build();
        var settings = Settings(api); settings.Environment = environment;
        var provider = new NestPayPaymentService(Options.Create(settings), new NestPayBankCatalog(config), new NestPayStatusQueryUnavailable());
        Assert.Equal(expected, provider.IsConfigured);
        settings.IsEnabled = false; Assert.False(provider.IsConfigured);
    }

    [Fact]
    public async Task NoApiRefundCreatesManualDecisionWithoutHttp()
    {
        using var bank = new Bank();
        var provider = new NestPayPaymentService(Options.Create(Settings(false)), NestPayTests.Catalog(), bank.Api());
        var result = await provider.RefundAsync(Refund());
        Assert.True(result.OutcomeUnknown); Assert.False(result.Success); Assert.Equal("manual", result.ProviderReference);
        Assert.Equal(NestPayApiClient.ManualMessage, result.ErrorMessage); Assert.Empty(bank.Sent);
    }
    [Fact]
    public async Task FactoryLogsNeverContainXmlOrCredentialsAndLegacyEncodingIsReadable()
    {
        using var bank = new Bank();
        _ = bank.Api(); // Registers the bank documentation's ISO-8859-9 response encoding.
        bank.Respond = _ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(
            System.Text.Encoding.GetEncoding("iso-8859-9").GetBytes("<?xml version='1.0' encoding='ISO-8859-9'?>" + Reply().Replace("must never persist","Türkçe gizli metin"))) };
        var logs = new CaptureLogs();
        var services = new ServiceCollection().AddLogging(b=>b.SetMinimumLevel(LogLevel.Trace).AddProvider(logs));
        services.AddHttpClient(NestPayApiClient.ClientName,c=>c.Timeout=TimeSpan.FromSeconds(30)).ConfigurePrimaryHttpMessageHandler(()=>bank);
        using var provider=services.BuildServiceProvider();
        var factory=provider.GetRequiredService<IHttpClientFactory>();
        Assert.Equal(TimeSpan.FromSeconds(30),factory.CreateClient(NestPayApiClient.ClientName).Timeout);
        var result=await new NestPayApiClient(factory,NestPayTests.Catalog()).RefundAsync(Settings(),Refund(),false);
        Assert.True(result.Success);
        var text=string.Join(Environment.NewLine,logs.Messages);
        Assert.NotEmpty(logs.Messages);
        foreach(var secret in new[]{Settings().ApiUser,Settings().ApiPassword,Settings().StoreKey,"CC5Request","CC5Response","Türkçe gizli metin"})
        {Assert.DoesNotContain(secret,text);Assert.DoesNotContain(secret,result.RawResponse);}
    }
    private sealed class CaptureLogs : ILoggerProvider, ILogger
    {
        public List<string> Messages = [];
        public ILogger CreateLogger(string categoryName)=>this;
        public IDisposable? BeginScope<TState>(TState state) where TState:notnull=>null;
        public bool IsEnabled(LogLevel level)=>true;
        public void Log<TState>(LogLevel level,EventId id,TState state,Exception? error,Func<TState,Exception?,string> format)=>Messages.Add(format(state,error));
        public void Dispose(){}
    }

}
