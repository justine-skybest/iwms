using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using System.Linq.Expressions;
using WMS.Api.Data;
using WMS.Api.Dtos.Transfer;
using WMS.Api.Entities;

namespace WMS.Api.Endpoints;

public static class TransferEndpoint
{
    public static RouteGroupBuilder MapTransferEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("transfers")
            .WithTags("Transfers")
            .WithParameterValidation();

        // -----------------------------------------------------------------------------
        // Pallet Location Endpoints
        // -----------------------------------------------------------------------------
        group.MapGet("/pallet/locate/id/{palletId:int}/{warehouseId:int}", async (int palletId, int warehouseId, WMSContext dbContext) =>
            await LocatePallet(dbContext, pallet => pallet.Id == palletId && pallet.WarehouseId == warehouseId)
        )
        .WithName("LocatePalletById")
        .WithSummary("Locate a pallet by its primary key ID")
        .WithDescription("Finds a pallet by its database ID within a warehouse and returns its current bin location, if checked in.")
        .Produces<PalletLocationDto>(StatusCodes.Status200OK);

        group.MapGet("/pallet/locate/number/{palletNumber:int}/{warehouseId:int}", async (int palletNumber, int warehouseId, WMSContext dbContext) =>
            await LocatePallet(dbContext, pallet => pallet.PalletNumber == palletNumber && pallet.WarehouseId == warehouseId)
        )
        .WithName("LocatePalletByNumber")
        .WithSummary("Locate a pallet by its pallet number")
        .WithDescription("Finds a pallet by pallet number within a warehouse and returns its current bin location, if checked in.")
        .Produces<PalletLocationDto>(StatusCodes.Status200OK);

        group.MapGet("/pallet/locate/qrcode/{hashCode:int}/{warehouseId:int}", async (int hashCode, int warehouseId, WMSContext dbContext) =>
            await LocatePallet(dbContext, pallet => pallet.PalletHashCode == hashCode && pallet.WarehouseId == warehouseId)
        )
        .WithName("LocatePalletByQrCode")
        .WithSummary("Locate a pallet by its QR code hash")
        .WithDescription("Finds a pallet by its QR code hash within a warehouse and returns its current bin location, if checked in.")
        .Produces<PalletLocationDto>(StatusCodes.Status200OK);

        // -----------------------------------------------------------------------------
        // Pallet & Item Transfer Operations
        // -----------------------------------------------------------------------------
        group.MapPost("/pallet", async (TransferPalletDto request, WMSContext dbContext) =>
        {
            var checkIn = await dbContext.CheckIns
                .Include(checkIn => checkIn.Bins)
                .Include(checkIn => checkIn.ReceivedProducts)
                .FirstOrDefaultAsync(checkIn => checkIn.PalletId == request.PalletId);

            if (checkIn is null)
            {
                return Results.Ok(new TransferResultDto(false, "This pallet is not currently checked in to any bin location."));
            }

            var toBin = await dbContext.Bins.Include(bin => bin.Rack).FirstOrDefaultAsync(bin => bin.Id == request.ToBinId);
            if (toBin is null)
            {
                return Results.Ok(new TransferResultDto(false, "Destination bin not found."));
            }

            if (checkIn.Bins.Any(bin => bin.Id == request.ToBinId))
            {
                return Results.Ok(new TransferResultDto(false, "The pallet is already in that bin location."));
            }

            if (await IsBinOccupied(dbContext, request.ToBinId, excludeCheckInId: checkIn.Id))
            {
                return Results.Ok(new TransferResultDto(false, "The destination bin location is already occupied."));
            }

            var fromBinId = checkIn.Bins.First().Id;

            // 1. Unlink the Pallet and its Received Products from the source CheckIn
            var palletId = checkIn.PalletId;
            checkIn.PalletId = null;

            var productsToMove = checkIn.ReceivedProducts.ToList();
            foreach (var product in productsToMove)
            {
                checkIn.ReceivedProducts.Remove(product);
            }

            // 2. Create a brand new CheckIn entry for the destination Bin
            var newCheckIn = new CheckIn
            {
                CheckInType = string.IsNullOrWhiteSpace(checkIn.CheckInType) ? "ByPallet" : checkIn.CheckInType,
                PalletId = palletId,
                Bins = new List<Bin> { toBin },
                ReceivedProducts = productsToMove,
                CheckInDate = DateTime.Now,
                Notes = AppendTransferNote(null, request.Notes)
            };

            dbContext.CheckIns.Add(newCheckIn);

            // 3. Log the Transfer
            dbContext.TransferLogs.Add(new TransferLog
            {
                TransferType = "Pallet",
                WarehouseId = toBin.Rack!.WarehouseId,
                PalletId = request.PalletId,
                FromBinId = fromBinId,
                ToBinId = toBin.Id,
                TransferDate = DateTime.Now,
                Notes = request.Notes
            });

            await dbContext.SaveChangesAsync();

            return Results.Ok(new TransferResultDto(true, "Pallet successfully transferred."));
        })
        .WithName("TransferPallet")
        .WithSummary("Transfer a whole pallet to a new bin")
        .WithDescription("Moves a checked-in pallet and its contents from its current bin into a new check-in record at the destination bin, logging the transfer.")
        .Accepts<TransferPalletDto>("application/json")
        .Produces<TransferResultDto>(StatusCodes.Status200OK);

        group.MapPost("/item", async (TransferItemDto request, WMSContext dbContext) =>
        {
            var checkIn = await dbContext.CheckIns
                .Include(checkIn => checkIn.Bins)
                .Include(checkIn => checkIn.ReceivedProducts)
                .FirstOrDefaultAsync(checkIn => checkIn.Id == request.FromCheckInId);

            if (checkIn is null)
            {
                return Results.Ok(new TransferResultDto(false, "Source check-in record not found."));
            }

            var receivedProduct = checkIn.ReceivedProducts.FirstOrDefault(receivedProduct => receivedProduct.Id == request.ReceivedProductId);
            if (receivedProduct is null)
            {
                return Results.Ok(new TransferResultDto(false, "This item is not part of the source location."));
            }

            var toBin = await dbContext.Bins.Include(bin => bin.Rack).FirstOrDefaultAsync(bin => bin.Id == request.ToBinId);
            if (toBin is null)
            {
                return Results.Ok(new TransferResultDto(false, "Destination bin not found."));
            }

            if (checkIn.Bins.Any(bin => bin.Id == request.ToBinId))
            {
                return Results.Ok(new TransferResultDto(false, "This item is already in that bin location."));
            }

            if (await IsBinOccupied(dbContext, request.ToBinId))
            {
                return Results.Ok(new TransferResultDto(false, "The destination bin location is already occupied."));
            }

            var fromBinId = checkIn.Bins.First().Id;

            checkIn.ReceivedProducts.Remove(receivedProduct);

            var newCheckIn = new CheckIn
            {
                CheckInType = "ByItem",
                Bins = new List<Bin> { toBin },
                ReceivedProducts = new List<ReceivedProduct> { receivedProduct },
                CheckInDate = DateTime.Now,
                Notes = AppendTransferNote(null, request.Notes)
            };
            dbContext.CheckIns.Add(newCheckIn);

            dbContext.TransferLogs.Add(new TransferLog
            {
                TransferType = "Item",
                WarehouseId = toBin.Rack!.WarehouseId,
                ReceivedProductId = receivedProduct.Id,
                FromBinId = fromBinId,
                ToBinId = toBin.Id,
                TransferDate = DateTime.Now,
                Notes = request.Notes
            });

            await dbContext.SaveChangesAsync();

            return Results.Ok(new TransferResultDto(true, "Item successfully transferred."));
        })
        .WithName("TransferItem")
        .WithSummary("Transfer a single item to a new bin")
        .WithDescription("Moves a single received product out of its current check-in and into a new check-in at the destination bin, logging the transfer.")
        .Accepts<TransferItemDto>("application/json")
        .Produces<TransferResultDto>(StatusCodes.Status200OK);

        // -----------------------------------------------------------------------------
        // Query & Report Endpoints
        // -----------------------------------------------------------------------------
        group.MapGet("/report", async (DateTime from, DateTime to, int? warehouseId, WMSContext dbContext) =>
        {
            var query = dbContext.TransferLogs
                .Where(log => log.TransferDate.Date >= from.Date && log.TransferDate.Date <= to.Date);

            if (warehouseId.HasValue && warehouseId.Value > 0)
            {
                query = query.Where(log => log.WarehouseId == warehouseId);
            }

            var logs = await query.OrderByDescending(log => log.TransferDate).ToListAsync();

            var palletIds = logs.Where(log => log.PalletId.HasValue).Select(log => log.PalletId!.Value).Distinct().ToList();
            var receivedProductIds = logs.Where(log => log.ReceivedProductId.HasValue).Select(log => log.ReceivedProductId!.Value).Distinct().ToList();
            var binIds = logs.SelectMany(log => new[] { log.FromBinId, log.ToBinId }).Distinct().ToList();

            var pallets = await dbContext.Pallets
                .Where(pallet => palletIds.Contains(pallet.Id))
                .Select(pallet => new { pallet.Id, pallet.PalletNumber })
                .ToDictionaryAsync(pallet => pallet.Id, pallet => pallet.PalletNumber);

            var products = await dbContext.ReceivedProducts
                .Where(receivedProduct => receivedProductIds.Contains(receivedProduct.Id))
                .Select(receivedProduct => new { receivedProduct.Id, Name = receivedProduct.Product!.Name })
                .ToDictionaryAsync(receivedProduct => receivedProduct.Id, receivedProduct => receivedProduct.Name);

            var bins = await dbContext.Bins
                .Where(bin => binIds.Contains(bin.Id))
                .Select(bin => new
                {
                    bin.Id,
                    Location = bin.Rack!.Name + " / Bay " + bin.Bay!.BayNumber + " / Level " + bin.Level!.LevelNumber + " / " + bin.BinNames!.BinName
                })
                .ToDictionaryAsync(bin => bin.Id, bin => bin.Location);

            var result = logs.Select(log => new TransferLogDto(
                log.Id,
                log.TransferType,
                log.PalletId.HasValue && pallets.TryGetValue(log.PalletId.Value, out var palletNumber)
                    ? $"Pallet #{palletNumber}"
                    : log.ReceivedProductId.HasValue && products.TryGetValue(log.ReceivedProductId.Value, out var productName)
                        ? productName
                        : "Unknown",
                log.FromBinId.HasValue && bins.TryGetValue(log.FromBinId.Value, out var fromLoc) ? fromLoc : "Unknown",
                log.ToBinId.HasValue && bins.TryGetValue(log.ToBinId.Value, out var toLoc) ? toLoc : "Unknown",
                log.TransferDate,
                log.Notes
            )).ToList();

            return Results.Ok(result);
        })
        .WithName("GetTransferReport")
        .WithSummary("Get a transfer log report")
        .WithDescription("Returns transfer log entries within a date range, optionally scoped to a single warehouse.")
        .Produces<List<TransferLogDto>>(StatusCodes.Status200OK);

        group.MapGet("/item/bin/{binId:int}", async (int binId, WMSContext dbContext) =>
        {
            var checkIns = await dbContext.CheckIns
                .Where(checkIn => checkIn.Bins.Any(bin => bin.Id == binId))
                .Include(checkIn => checkIn.ReceivedProducts)
                    .ThenInclude(receivedProduct => receivedProduct.Product)
                .Include(checkIn => checkIn.ReceivedProducts)
                    .ThenInclude(receivedProduct => receivedProduct.Receiving)
                .ToListAsync();

            var items = checkIns
                .SelectMany(checkIn => checkIn.ReceivedProducts.Select(receivedProduct => new ItemLocationSummaryDto(
                    receivedProduct.Id,
                    checkIn.Id,
                    receivedProduct.Product!.Name,
                    receivedProduct.Product!.TypeOfPackage,
                    receivedProduct.Quantity,
                    receivedProduct.Receiving!.Series
                )))
                .ToList();

            return Results.Ok(items);
        })
        .WithName("GetItemsInBin")
        .WithSummary("List individually checked-in items in a bin")
        .WithDescription("Returns item-level (non-pallet) received products currently checked in to the given bin.")
        .Produces<List<ItemLocationSummaryDto>>(StatusCodes.Status200OK);

        return group;
    }

    private static async Task<IResult> LocatePallet(
      WMSContext dbContext,
      Expression<Func<Pallet, bool>> predicate,
      CancellationToken cancellationToken = default)
    {
        var pallet = await dbContext.Pallets
            .AsNoTracking()
            .FirstOrDefaultAsync(predicate, cancellationToken);

        if (pallet is null)
        {
            return Results.Ok(new PalletLocationDto(0, 0, 0, 0, null, null, null, "Pallet not found."));
        }

        // Find the latest ACTIVE check-in
        var activeCheckIn = await dbContext.CheckIns
            .AsNoTracking()
            .Where(checkIn => checkIn.PalletId == pallet.Id && checkIn.IsActive)
            .OrderByDescending(checkIn => checkIn.CheckInDate)
            .Include(checkIn => checkIn.Bins)
                .ThenInclude(bin => bin.Rack)
                    .ThenInclude(rack => rack!.Warehouse)
            .Include(checkIn => checkIn.Bins)
                .ThenInclude(bin => bin.Bay)
            .Include(checkIn => checkIn.Bins)
                .ThenInclude(bin => bin.Level)
            .Include(checkIn => checkIn.Bins)
                .ThenInclude(bin => bin.BinNames)
            .FirstOrDefaultAsync(cancellationToken);

        if (activeCheckIn is null || activeCheckIn.Bins.Count == 0)
        {
            return Results.Ok(new PalletLocationDto(
                pallet.Id, pallet.WarehouseId, pallet.PalletNumber, pallet.PalletHashCode,
                null, null, null,
                "This pallet is currently empty or not checked in to any bin location."
            ));
        }

        var bin = activeCheckIn.Bins.First();

        var locationParts = new[]
        {
            bin.Rack?.Warehouse?.Name,
            bin.Rack?.Name,
            bin.Bay is not null ? $"Bay {bin.Bay.BayNumber}" : null,
            bin.Level is not null ? $"Level {bin.Level.LevelNumber}" : null,
            bin.BinNames?.BinName
        }.Where(part => !string.IsNullOrWhiteSpace(part));

        var location = locationParts.Any()
            ? string.Join(" / ", locationParts)
            : $"Bin #{bin.Id}";

        return Results.Ok(new PalletLocationDto(
            pallet.Id, pallet.WarehouseId, pallet.PalletNumber, pallet.PalletHashCode,
            activeCheckIn.Id, bin.Id,
            location,
            null
        ));
    }

    private static async Task<bool> IsBinOccupied(
        WMSContext dbContext,
        int binId,
        int? excludeCheckInId = null,
        CancellationToken cancellationToken = default)
    {
        // 1. Fetch only ACTIVE check-ins currently residing in this bin
        var activeCheckIns = await dbContext.CheckIns
            .AsNoTracking()
            .Where(ci => ci.IsActive)
            .Where(ci => ci.Bins.Any(bin => bin.Id == binId))
            .Where(ci => excludeCheckInId == null || ci.Id != excludeCheckInId)
            .Include(ci => ci.ReceivedProducts)
            .Include(ci => ci.Pallet)
                .ThenInclude(p => p!.ReceivedProducts)
            .ToListAsync(cancellationToken);

        if (activeCheckIns.Count == 0)
        {
            return false;
        }

        // 2. Collect all distinct product IDs across active check-ins (both direct and via pallet)
        var activeCheckInIds = activeCheckIns.Select(ci => ci.Id).ToList();

        var allProductIds = activeCheckIns
            .SelectMany(ci => ci.ReceivedProducts
                .Concat(ci.Pallet?.ReceivedProducts ?? Enumerable.Empty<ReceivedProduct>()))
            .Select(rp => rp.Id)
            .Distinct()
            .ToList();

        // If an active pallet/check-in exists with no products assigned yet, the bin is physically reserved
        if (allProductIds.Count == 0)
        {
            return true;
        }

        // 3. Batch query: Get all picked sums for these check-ins and products in a single database round-trip
        var pickedTotals = await dbContext.PickedProducts
                .AsNoTracking()
                .Where(pp => pp.ManualPicking != null &&
                             pp.ManualPicking.CheckInId.HasValue &&
                             activeCheckInIds.Contains(pp.ManualPicking.CheckInId.Value) &&
                             allProductIds.Contains(pp.ReceivedProductId))
                .GroupBy(pp => new
                {
                    CheckInId = pp.ManualPicking!.CheckInId!.Value,
                    pp.ReceivedProductId
                })
                .Select(g => new
                {
                    g.Key.CheckInId,
                    g.Key.ReceivedProductId,
                    TotalPicked = g.Sum(pp => (int?)pp.QuantityPicked) ?? 0
                })
                .ToDictionaryAsync(
                    x => (x.CheckInId, x.ReceivedProductId),
                    x => x.TotalPicked,
                    cancellationToken);

        // 4. In-memory evaluation: check if any item in this bin has remaining unpicked stock
        foreach (var checkIn in activeCheckIns)
        {
            var products = checkIn.ReceivedProducts
                .Concat(checkIn.Pallet?.ReceivedProducts ?? Enumerable.Empty<ReceivedProduct>())
                .DistinctBy(p => p.Id);

            foreach (var product in products)
            {
                pickedTotals.TryGetValue((checkIn.Id, product.Id), out var totalPicked);

                if (totalPicked < product.Quantity)
                {
                    return true; // Bin contains physical unpicked inventory
                }
            }
        }

        return false;
    }

    private static string? AppendTransferNote(string? existingNotes, string? transferNotes)
    {
        var note = string.IsNullOrWhiteSpace(transferNotes) ? "Transferred" : $"Transferred: {transferNotes}";
        return string.IsNullOrWhiteSpace(existingNotes) ? note : $"{existingNotes} | {note}";
    }
}