using System.Collections.Generic;

namespace IndirectRendering.Collections;

/// <summary>
/// Hands out contiguous ranges of indices from 0, reusing the lowest free
/// range that fits before growing.
/// </summary>
internal sealed class ContiguousRangeAllocator
{
	private readonly List<bool> usedByIndex = new();

	// One past the highest index in use.
	internal int End => usedByIndex.Count;

	/// <returns>The first index of the range.</returns>
	internal int Allocate(int count)
	{
		var run = 0;
		for (var index = 0; index < usedByIndex.Count; index += 1)
		{
			run = usedByIndex[index] ? 0 : run + 1;
			if (run == count)
			{
				return Mark(index - count + 1, count, true);
			}
		}

		var start = usedByIndex.Count - run;
		while (usedByIndex.Count < start + count)
		{
			usedByIndex.Add(false);
		}

		return Mark(start, count, true);
	}

	internal void Free(int start, int count)
	{
		Mark(start, count, false);
		while (usedByIndex.Count != 0 && !usedByIndex[usedByIndex.Count - 1])
		{
			usedByIndex.RemoveAt(usedByIndex.Count - 1);
		}
	}

	private int Mark(int start, int count, bool used)
	{
		for (var index = start; index < start + count; index += 1)
		{
			usedByIndex[index] = used;
		}

		return start;
	}
}
