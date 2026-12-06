using System.Security.Cryptography;
using System.Text;
using Core.Rag.Domain;

namespace Core.Rag.Workflows;

public enum ApprovalDecision
{
    Approve,
    Reject
}

/// <summary>Deterministic policy validation; no model is involved.</summary>
public sealed class ProposalPolicyValidator(int maxBodyLength = 2000)
{
    public PolicyValidationResult Validate(ProposalArtifact proposal, ContextAssembly context)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        ArgumentNullException.ThrowIfNull(context);

        var violations = new List<PolicyViolation>();
        if (string.IsNullOrWhiteSpace(proposal.Title) || string.IsNullOrWhiteSpace(proposal.Body))
        {
            violations.Add(new PolicyViolation("empty-content", "Title and body are required."));
        }

        if (proposal.Body.Length > maxBodyLength)
        {
            violations.Add(new PolicyViolation("body-too-long", "Body exceeds the configured limit."));
        }

        if (proposal.EvidenceChunkIds.Count == 0)
        {
            violations.Add(new PolicyViolation("no-evidence", "At least one evidence chunk is required."));
        }

        var known = context.Included.Select(r => r.Chunk.ChunkId).ToHashSet(StringComparer.Ordinal);
        foreach (var id in proposal.EvidenceChunkIds.Where(id => !known.Contains(id)))
        {
            violations.Add(new PolicyViolation("unknown-evidence", $"Evidence '{id}' is not part of the assembled context."));
        }

        return new PolicyValidationResult(violations.Count == 0, violations);
    }
}

/// <summary>Append-only audit log of receipts.</summary>
public sealed class AuditLog
{
    private readonly object _gate = new();
    private readonly List<AuditReceipt> _receipts = [];

    /// <summary>Snapshot of the receipts recorded so far (safe to enumerate while other threads append).</summary>
    public IReadOnlyList<AuditReceipt> Receipts
    {
        get
        {
            lock (_gate)
            {
                return [.. _receipts];
            }
        }
    }

    public void Append(AuditReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        lock (_gate)
        {
            _receipts.Add(receipt);
        }
    }
}

/// <summary>Workflow 3: proposal -> deterministic validation -> human approval gate -> immutable receipt.</summary>
public sealed class ProposalApprovalWorkflow(
    ProposalPolicyValidator validator,
    AuditLog auditLog,
    TimeProvider timeProvider,
    Func<string>? receiptIdFactory = null)
{
    private readonly Func<string> _receiptIdFactory = receiptIdFactory ?? (() => Guid.CreateVersion7().ToString());

    public AuditReceipt Run(ProposalArtifact proposal, ContextAssembly context, ApprovalDecision? humanDecision, string actor)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);

        var validation = validator.Validate(proposal, context);
        var decision = (validation.Passed, humanDecision) switch
        {
            (false, _) => "rejected-by-policy",
            (true, null) => "pending-human-approval",
            (true, ApprovalDecision.Approve) => "approved",
            _ => "rejected-by-human"
        };

        var receipt = new AuditReceipt(
            ReceiptId: _receiptIdFactory(),
            ProposalId: proposal.ProposalId,
            ProposalHash: Hash(proposal),
            PolicyPassed: validation.Passed,
            ApprovalRequired: true,
            Decision: decision,
            Actor: actor,
            RecordedAt: timeProvider.GetUtcNow());

        auditLog.Append(receipt);
        return receipt;
    }

    private static string Hash(ProposalArtifact proposal)
    {
        var canonical = string.Join('\n', proposal.ProposalId, proposal.Title, proposal.Body, string.Join(',', proposal.EvidenceChunkIds));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }
}
