using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Picer.Core.Data;
using Picer.Core.Identity;
using Picer.Core.People;

namespace Picer.IndexService.Identity;

public sealed partial class SpaceSyncApi
{
    private static IResult ApplyFaceClassification(HttpContext context, string path, byte[] payload, PicerDatabase database,
        AuthorizedDevice device)
    {
        using var transaction = database.BeginTransaction();
        using var state = database.Command("""
            SELECT epoch FROM mirror_revision WHERE id=1
            AND EXISTS(SELECT 1 FROM sync_space_state WHERE id=1 AND state='active')
            """);
        state.Transaction = transaction;
        var epoch = state.ExecuteScalar() as string;
        if (epoch is null || context.Request.Headers["X-Picer-Mirror-Epoch"].ToString() != epoch)
            return Results.Conflict(new { error = "remote_baseline_required" });
        var protector = context.RequestServices.GetRequiredService<IDataProtectionProvider>()
            .CreateProtector("Picer.FaceClassificationUndo", device.SpaceId, device.DeviceId, epoch)
            .ToTimeLimitedDataProtector();
        try
        {
            var people = new PeopleService(database);
            FaceClassificationUndo receipt;
            string? token;
            if (path.EndsWith("/classify", StringComparison.Ordinal))
            {
                var change = DeviceAuthorization.ReadDocument<FaceClassificationChange>(payload, 256 * 1024);
                receipt = people.ApplyClassificationChange(change, transaction);
                token = receipt.Changed == 0 ? null
                    : protector.Protect(JsonSerializer.Serialize(receipt, DeviceAuthorization.Json), TimeSpan.FromHours(8));
            }
            else
            {
                var request = DeviceAuthorization.ReadDocument<FaceClassificationUndoRequest>(payload, 8 * 1024 * 1024);
                receipt = JsonSerializer.Deserialize<FaceClassificationUndo>(protector.Unprotect(request.Token), DeviceAuthorization.Json)
                    ?? throw new InvalidOperationException("face_classification_receipt_invalid");
                people.UndoClassificationChange(receipt, transaction);
                token = null;
            }
            var ids = receipt.After.Select(value => value.FaceId).ToHashSet();
            var edits = database.GetPendingMetadataEdits(transaction).Where(edit => ids.Contains(edit.EntityId)
                && edit.Kind is "face-state" or "face-rejection").ToArray();
            var accepted = database.AcceptMetadataEditsInTransaction(edits, transaction);
            transaction.Commit();
            return Results.Json(new FaceClassificationChangeResult(receipt.Changed, token, accepted));
        }
        catch (Exception exception) when (exception is KeyNotFoundException or InvalidOperationException or CryptographicException
            || exception is SqliteException { SqliteErrorCode: 19 })
        {
            return Results.Conflict(new { error = "face_classification_conflict" });
        }
    }
}
