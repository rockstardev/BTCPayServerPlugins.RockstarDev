using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using BTCPayServer.RockstarDev.Plugins.BitcoinStacker.Data.Models;
using CsvHelper;
using Newtonsoft.Json;

namespace BTCPayServer.RockstarDev.Plugins.BitcoinStacker.Services;

public class ExchangeOrderExport
{
    public string Process(IEnumerable<DbExchangeOrder> orders, string fileFormat)
    {
        var list = orders.Select(order => new ExportExchangeOrder
        {
            Id = order.Id.ToString(),
            Operation = order.Operation.ToString(),
            Amount = order.Amount,
            Created = order.Created,
            CreatedBy = order.CreatedBy,
            CreatedForDate = order.CreatedForDate,
            State = order.State.ToString(),
            TargetAmount = order.TargetAmount,
            ConversionRate = order.ConversionRate,
            DepositId = order.DepositId,
            DelayUntil = order.DelayUntil
        }).ToList();

        return fileFormat switch
        {
            "json" => ProcessJson(list),
            "csv" => ProcessCsv(list),
            _ => throw new Exception("Export format not supported")
        };
    }

    private static string ProcessJson(List<ExportExchangeOrder> orders)
    {
        var serializerSett = new JsonSerializerSettings { ReferenceLoopHandling = ReferenceLoopHandling.Ignore };
        var json = JsonConvert.SerializeObject(orders, Formatting.Indented, serializerSett);
        return json;
    }

    private static string ProcessCsv(IEnumerable<ExportExchangeOrder> orders)
    {
        using StringWriter writer = new();
        using var csvWriter = CsvWriter.Create(writer, new CsvWriterOptions
        {
            FormatProvider = CultureInfo.InvariantCulture,
            NewLine = "\r\n"
        }, leaveOpen: true);
        csvWriter.WriteHeader(["Order Id", "Operation", "Amount (USD)", "Created", "Created By",
            "Created For Date", "State", "Target Amount (BTC)", "Conversion Rate", "Deposit Id", "Delay Until"]);
        foreach (var order in orders)
        {
            csvWriter.WriteField(order.Id);
            csvWriter.WriteField(order.Operation);
            csvWriter.WriteField(order.Amount);
            csvWriter.WriteField(order.Created.ToString(CultureInfo.InvariantCulture));
            csvWriter.WriteField(order.CreatedBy);
            csvWriter.WriteField(order.CreatedForDate?.ToString(CultureInfo.InvariantCulture));
            csvWriter.WriteField(order.State);
            csvWriter.WriteField(order.TargetAmount);
            csvWriter.WriteField(order.ConversionRate);
            csvWriter.WriteField(order.DepositId);
            csvWriter.WriteField(order.DelayUntil?.ToString(CultureInfo.InvariantCulture));
            csvWriter.EndRecord();
        }
        csvWriter.Flush();
        return writer.ToString();
    }
}

public class ExportExchangeOrder
{
    public string Id { get; set; } = string.Empty;

    public string Operation { get; set; } = string.Empty;

    public decimal Amount { get; set; }

    public DateTimeOffset Created { get; set; }

    public string CreatedBy { get; set; } = string.Empty;

    public DateTimeOffset? CreatedForDate { get; set; }

    public string State { get; set; } = string.Empty;

    public decimal? TargetAmount { get; set; }

    public decimal? ConversionRate { get; set; }

    public string? DepositId { get; set; }

    public DateTimeOffset? DelayUntil { get; set; }
}
