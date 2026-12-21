namespace SharpTS.Runtime;

/// <summary>
/// Byte operations for the Uint8Array codecs. Decode returns the input position
/// after the last committed chunk, or -1 on a syntax error. Completed chunks stay
/// in the destination even when the next chunk is malformed.
/// </summary>
internal static class Uint8ArrayCodec
{
    internal const string Base64 = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
    internal const string Base64Url = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";
    internal const string Whitespace = "\t\n\f\r ";
    internal const string Hex = "0123456789abcdefABCDEF";

    internal static string Encode(byte[] buffer, int offset, int length, bool hex, bool url, bool omitPadding)
    {
        if (hex) return Convert.ToHexStringLower(buffer, offset, length);
        string result = Convert.ToBase64String(buffer, offset, length);
        if (url) result = result.Replace('+', '-').Replace('/', '_');
        return omitPadding ? result.TrimEnd('=') : result;
    }

    internal static int Decode(string input, byte[] buffer, int offset, int length, bool hex,
        bool url, string lastChunkHandling, out int written)
    {
        written = 0;
        if (hex)
        {
            // Even a zero-length destination must reject an odd-length hex string.
            if ((input.Length & 1) != 0) return -1;
            while (written < length && written < input.Length / 2)
            {
                int hi = Hex.IndexOf(input[2 * written]);
                int lo = Hex.IndexOf(input[2 * written + 1]);
                if (hi < 0 || lo < 0) return -1;
                if (hi >= 16) hi -= 6;
                if (lo >= 16) lo -= 6;
                buffer[offset + written++] = (byte)((hi << 4) | lo);
            }
            return written * 2;
        }

        string alphabet = url ? Base64Url : Base64;
        int index = 0, read = 0, bits = 0, digits = 0;
        while (written < length)
        {
            index = SkipWhitespace(input, index);
            if (index == input.Length)
            {
                if (digits == 0) return index;
                if (lastChunkHandling == "stop-before-partial") return read;
                if (lastChunkHandling == "strict" || digits == 1) return -1;
                break;
            }
            char c = input[index++];
            if (c == '=')
            {
                if (digits < 2) return -1;
                index = SkipWhitespace(input, index);
                if (digits == 2)
                {
                    if (index == input.Length)
                        return lastChunkHandling == "stop-before-partial" ? read : -1;
                    if (input[index++] != '=') return -1;
                    index = SkipWhitespace(input, index);
                }
                if (index != input.Length) return -1;
                if (lastChunkHandling == "strict" && (bits & (digits == 2 ? 15 : 3)) != 0)
                    return -1;
                break;
            }
            int digit = alphabet.IndexOf(c);
            if (digit < 0) return -1;
            // Check the next digit before deciding the chunk will not fit.
            // A padded final group can still fit in one or two remaining bytes.
            if (digits > length - written) return read;
            bits = (bits << 6) | digit;
            if (++digits < 4) continue;
            buffer[offset + written++] = (byte)(bits >> 16);
            buffer[offset + written++] = (byte)(bits >> 8);
            buffer[offset + written++] = (byte)bits;
            bits = digits = 0;
            read = index;
        }
        if (digits == 0) return read;
        if (digits == 2)
        {
            buffer[offset + written++] = (byte)(bits >> 4);
        }
        else
        {
            buffer[offset + written++] = (byte)(bits >> 10);
            buffer[offset + written++] = (byte)(bits >> 2);
        }
        return input.Length;
    }

    private static int SkipWhitespace(string input, int index)
    {
        while (index < input.Length && Whitespace.Contains(input[index])) index++;
        return index;
    }
}
