using System.Collections.Immutable;
using System.Buffers.Binary;
using DfoServer.Game.Accounts;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.GameWorld.Items;

namespace DfoServer.Game.Activity;

internal sealed class ActivenessService(IActivenessStore repository, ItemCatalog items, TimeProvider? time = null)
{
    public const uint Route = 0x31505041; // "APP1"
    readonly TimeProvider clock = time ?? TimeProvider.System;

    public ActivenessSnapshot Read(AccountOwners.Lease owner, ushort characterId) =>
        repository.ReadActiveness(owner, characterId, clock.GetUtcNow());

    public ActivenessClaimResult Claim(AccountOwners.Lease owner, ushort characterId, int claim, int day,
        long fingerprint, long generation)
    {
        if (claim is < 1 or > 3) return new(Read(owner, characterId), ActivenessClaimStatus.Failed);
        var at = clock.GetUtcNow();
        var reward = ActivenessCatalog.Rewards[claim - 1];
        var config = ActivenessConfig.Rewards[claim - 1];
        ImmutableArray<InventoryItem> attachments;
        try
        {
            var builder = ImmutableArray.CreateBuilder<InventoryItem>();
            foreach (var item in config.Items)
                Add(builder, item.ItemId, item.Count, at);
            attachments = builder.ToImmutable();
        }
        catch (InvalidDataException)
        {
            return new(Read(owner, characterId), ActivenessClaimStatus.Failed);
        }
        string text = string.IsNullOrWhiteSpace(config.MailText)
            ? $"每日活跃度{reward.Required}点奖励已发放，请到邮件附件领取。"
            : config.MailText;
        return repository.ClaimActiveness(owner, characterId, claim, day, fingerprint, generation, at, attachments, text);
    }

    void Add(ImmutableArray<InventoryItem>.Builder builder, int itemId, int count, DateTimeOffset at)
    {
        if (itemId <= 0 || count <= 0) throw new InvalidDataException("活跃度奖励道具无效");
        var template = items.Get(itemId);
        int stack = Math.Max(1, template.StackLimit);
        int remaining = count;
        while (remaining > 0)
        {
            if (builder.Count >= 10) throw new InvalidDataException("活跃度奖励超过邮件附件上限");
            int take = Math.Min(stack, remaining);
            var core = InventoryRewardGrantService.Create(template, take, at);
            if (core.IsExpired(at.ToUnixTimeSeconds())) throw new InvalidDataException("活跃度奖励已过期");
            builder.Add(InventoryRewardGrantService.CreateItem(template, new(InventoryListType.Main, 0), core));
            remaining -= take;
        }
    }

    public static byte[] Encode(ActivenessSnapshot snapshot, ushort characterId, ulong generation, uint nonce,
        ActivenessClaimStatus status, bool replayed)
    {
        byte[] body = new byte[184];
        "APS2"u8.CopyTo(body);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(4), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(6), 184);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(8), (ushort)status);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(10), characterId);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(12), snapshot.Points);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(14), ActivenessCatalog.Rewards[2].Required);
        body[16] = snapshot.Claimed;
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(20), checked((uint)snapshot.Day));
        BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(24), checked((ulong)snapshot.Fingerprint));
        BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(32), generation);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(40), nonce);
        if (replayed) BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(44), 1);
        for (int i = 0; i < 8; i++)
        {
            int offset = 48 + i * 8;
            var task = ActivenessCatalog.Tasks[i];
            BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(offset), task.Id);
            BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(offset + 2), task.Target);
            BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(offset + 4), task.Points);
            BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(offset + 6), snapshot.Progress[i]);
        }
        for (int i = 0; i < 3; i++)
        {
            int offset = 112 + i * 24;
            var reward = ActivenessCatalog.Rewards[i];
            BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(offset), reward.Id);
            BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(offset + 2), reward.Required);
            BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(offset + 4), checked((uint)reward.HappyTokens));
            BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(offset + 8), checked((uint)reward.PotionId));
            BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(offset + 12), checked((uint)reward.PotionCount));
            BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(offset + 16), checked((uint)reward.InvitationId));
            BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(offset + 20), checked((uint)reward.InvitationCount));
        }
        return body;
    }
}
