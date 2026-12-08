#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace SharpHDL
{
    public sealed partial class Simulator
    {
        /// <summary>List all synchronous RAM names declared on this module.</summary>
        public IReadOnlyList<string> ListMemoryNames() =>
            module.Memories.Select(m => m.Name).ToArray();

        public int GetMemoryDepth(string name) => FindMemory(name).Depth;

        public int GetMemoryWidth(string name) => FindMemory(name).Width;

        /// <summary>Read one word from synchronous RAM <paramref name="name"/> at <paramref name="address"/>.</summary>
        public BigInteger ReadMemoryWord(string name, int address)
        {
            var ram = FindMemory(name);
            if ((uint)address >= (uint)ram.Depth)
                throw new ArgumentOutOfRangeException(nameof(address), $"Address {address} out of range [0, {ram.Depth}).");
            return memories[ram][address];
        }

        /// <summary>Write one word into synchronous RAM <paramref name="name"/> at <paramref name="address"/> (interactive RAM poke).</summary>
        public void WriteMemoryWord(string name, int address, BigInteger value)
        {
            var ram = FindMemory(name);
            if ((uint)address >= (uint)ram.Depth)
                throw new ArgumentOutOfRangeException(nameof(address), $"Address {address} out of range [0, {ram.Depth}).");
            Expr.Const(ram.Width, value);
            memories[ram][address] = value;
        }

        /// <summary>Snapshot all top-level input and output port values.</summary>
        public IReadOnlyDictionary<string, BigInteger> ReadAllPorts()
        {
            var dict = new Dictionary<string, BigInteger>(StringComparer.Ordinal);
            foreach (var p in module.Ports)
                dict[p.Name] = Read(p);
            return dict;
        }

        /// <summary>Snapshot all initialized register values.</summary>
        public IReadOnlyDictionary<string, BigInteger> ReadAllRegisters()
        {
            var dict = new Dictionary<string, BigInteger>(StringComparer.Ordinal);
            foreach (var s in module.Signals)
            {
                if (s.Kind == "reg" && state.TryGetValue(s, out var v))
                    dict[s.Name] = v;
            }
            return dict;
        }

        private SynchronousRam FindMemory(string name)
        {
            foreach (var ram in module.Memories)
                if (string.Equals(ram.Name, name, StringComparison.Ordinal))
                    return ram;
            throw new ArgumentException($"Unknown RAM '{name}'.", nameof(name));
        }
    }
}
