using System.Text.Json;
using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Tests;

public class SteamPricingTests
{
    [Theory]
    [InlineData("""{"4":{"success":false}}""", true)]
    [InlineData("""{"4":{"success":true,"data":[]}}""", false)]
    [InlineData("""{"4":{"success":null}}""", false)]
    [InlineData("""{"5":{"success":false}}""", false)]
    [InlineData("null", false)]
    public void OnlyExplicitSteamFailuresQualifyForReview(string response, bool expected)
    {
        using var json = JsonDocument.Parse(response);
        Assert.Equal(expected, SteamPrices.StoreLookupFailed(json.RootElement, 4));
    }

    [Fact]
    public void PriceOnlyBatchCanReturnAnEmptyArrayForFreeGames()
    {
        using var json = JsonDocument.Parse("""
            {
              "413150":{"success":true,"data":{"price_overview":{"currency":"USD","initial":1499,"final":1499,"discount_percent":0,"final_formatted":"$14.99"}}},
              "730":{"success":true,"data":[]}
            }
            """);
        var (price, status) = SteamPrices.Read(json.RootElement, 413150, false, "USD");

        Assert.Equal(PriceObservation.Priced, status);
        Assert.Equal(1499m, price!.Final);
        Assert.Equal("$14.99", price.FinalFormatted);
        Assert.Equal(PriceObservation.Free, SteamPrices.Read(json.RootElement, 730, true, "USD").Status);
        Assert.Equal(PriceObservation.Unavailable, SteamPrices.Read(json.RootElement, 730, false, "USD").Status);
        Assert.Equal(PriceObservation.Failed, SteamPrices.Read(json.RootElement, 999, false, "USD").Status);
    }

    [Fact]
    public void PreservesSteamAmountScaleAndRejectsUnexpectedCurrency()
    {
        using var json = JsonDocument.Parse("""
            {"413150":{"success":true,"data":{"price_overview":{"currency":"JPY","initial":148000,"final":148000,"discount_percent":0,"final_formatted":"¥ 1,480"}}}}
            """);
        var (price, status) = SteamPrices.Read(json.RootElement, 413150, false, "JPY");

        Assert.Equal(PriceObservation.Priced, status);
        Assert.Equal(148000m, price!.Final);
        Assert.Equal("¥ 1,480", price.FinalFormatted);
        Assert.Equal(PriceObservation.Failed, SteamPrices.Read(json.RootElement, 413150, false, "USD").Status);
    }

    [Theory]
    [InlineData("""{"success":false}""")]
    [InlineData("""{"success":true,"data":null}""")]
    [InlineData("""{"success":true,"data":{"price_overview":{"currency":"USD","initial":1499}}}""")]
    public void FailedOrMalformedResponsesDoNotBecomeUnavailablePrices(string entry)
    {
        using var json = JsonDocument.Parse("{\"4\":" + entry + "}");
        var (price, status) = SteamPrices.Read(json.RootElement, 4, false, "USD");
        Assert.Null(price);
        Assert.Equal(PriceObservation.Failed, status);
    }

    [Fact]
    public void ImportNormalizesSteamIdsWithoutConvertingThemToFloatingPoint()
    {
        Assert.Equal(["76561198000000001", "76561198000000002"],
            SteamLibrarySync.ParseSteamIds(" 76561198000000001, 76561198000000002 ,76561198000000001"));
        Assert.Throws<ArgumentException>(() => SteamLibrarySync.ParseSteamIds("76561198000000001&other=true"));
    }
}
