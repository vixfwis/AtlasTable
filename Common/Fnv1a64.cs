namespace AtlasTable.Common;

/// <summary>
/// 64-bit FNV-1a hash (Fowler–Noll–Vo; IETF draft-eastlake-fnv), the one hash used by this mod.
/// Results are stored on disk (palette hash in the .atlas file, section hashes in player files),
/// so they must stay stable across processes and versions: .NET's randomized HashCode cannot be used,
/// and changing this code invalidates saved hashes.
/// </summary>
/// <example>
/// var h = Fnv1a64.Create();
/// h.Add(someValue);
/// ulong result = h.Value;
/// </example>
public struct Fnv1a64
{
	private const ulong OffsetBasis = 14695981039346656037UL;
	private const ulong Prime = 1099511628211UL;

	public ulong Value;

	public static Fnv1a64 Create() => new() { Value = OffsetBasis };

	/// <summary>Standard FNV-1a step: xor in one value, multiply by the prime.</summary>
	public void Add(ulong v) => Value = (Value ^ v) * Prime;

	/// <summary>
	/// FNV-1a step for a whole 64-bit word instead of a single byte, followed by an xor-shift
	/// (h ^= h &gt;&gt; 29) to restore the mixing that byte-wise FNV gets from many small steps.
	/// </summary>
	public void AddWord(ulong word)
	{
		Add(word);
		Value ^= Value >> 29;
	}
}
