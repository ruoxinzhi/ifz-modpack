using System;
using System.Collections.Generic;
using System.Text;
using Newtonsoft.Json;

namespace IFZ.ModPack
{
    public static partial class NetPower
    {
        // Both transports preserve FIFO order. Indices refer only to the previous
        // projection for this seat, never to positions in the host's world.
        private sealed class Changes<T>
        {
            public List<int> Remove = new List<int>();
            public List<T> Add = new List<T>();
        }

        private sealed class GridEdit
        {
            public int Index;
            public bool Local;
            public Changes<string> Poles, Providers, Consumers;
        }

        private sealed class GraphDelta
        {
            public int Base;
            public Changes<Grid> Grids;
            public List<GridEdit> Edit = new List<GridEdit>();
            public Changes<Link> Links;
        }

        private const int MaxGraphChunks = 512;
        private static readonly JsonSerializerSettings GraphJson = new JsonSerializerSettings
        {
            TypeNameHandling = TypeNameHandling.None, MaxDepth = 16,
            NullValueHandling = NullValueHandling.Ignore,
            StringEscapeHandling = StringEscapeHandling.EscapeNonAscii
        };

        private static int CompareLinks(Link a, Link b)
        {
            int value = string.CompareOrdinal(a.PoleA, b.PoleA);
            if (value == 0) value = string.CompareOrdinal(a.PoleB, b.PoleB);
            return value == 0 ? string.CompareOrdinal(a.Consumer, b.Consumer) : value;
        }

        private static int CompareKeys(List<string> a, List<string> b)
        {
            int length = Math.Min(a.Count, b.Count);
            for (int i = 0; i < length; i++)
            {
                int c = string.CompareOrdinal(a[i], b[i]);
                if (c != 0) return c;
            }
            return a.Count.CompareTo(b.Count);
        }

        private static int CompareGrids(Grid a, Grid b)
        {
            int c = CompareKeys(a.Poles, b.Poles);
            if (c == 0) c = CompareKeys(a.Providers, b.Providers);
            if (c == 0) c = CompareKeys(a.Consumers, b.Consumers);
            return c == 0 ? a.Local.CompareTo(b.Local) : c;
        }

        private static Graph Project(string owner, Graph source)
        {
            if (owner == null) return source;
            var result = new Graph();
            var known = new Dictionary<string, bool>(StringComparer.Ordinal);
            Predicate<string> visible = delegate(string key)
            {
                bool value;
                if (!known.TryGetValue(key, out value)) known[key] = value = Visible(owner, key);
                return value;
            };
            foreach (Grid grid in source.Grids)
            {
                var view = new Grid { Local = grid.Local, Poles = grid.Poles.FindAll(visible),
                    Providers = grid.Providers.FindAll(visible), Consumers = grid.Consumers.FindAll(visible) };
                if (view.Poles.Count + view.Providers.Count + view.Consumers.Count != 0) result.Grids.Add(view);
            }
            result.Grids.Sort(CompareGrids);
            foreach (Link link in source.Links)
                if (visible(link.PoleA) && (link.PoleB.Length == 0 || visible(link.PoleB))
                    && (link.Consumer.Length == 0 || visible(link.Consumer))) result.Links.Add(link);
            return result;
        }

        // A merge of two sorted lists skips unchanged runs without serializing them.
        private static Changes<T> Difference<T>(List<T> before, List<T> after, Comparison<T> compare)
        {
            Changes<T> diff = null;
            int i = 0, j = 0;
            while (i < before.Count || j < after.Count)
            {
                int order = i == before.Count ? 1 : j == after.Count ? -1 : compare(before[i], after[j]);
                if (order == 0) { i++; j++; continue; }
                if (diff == null) diff = new Changes<T>();
                if (order < 0) diff.Remove.Add(i++);
                else diff.Add.Add(after[j++]);
            }
            return diff;
        }

        private static GraphDelta Delta(Graph before, Graph after, int epoch)
        {
            Changes<Grid> grids = Difference(before.Grids, after.Grids, CompareGrids);
            Changes<Link> links = Difference(before.Links, after.Links, CompareLinks);
            if (grids == null && links == null) return null;
            var delta = new GraphDelta { Base = epoch, Links = links, Grids = grids };
            if (grids == null) return delta;
            // Pair only unmatched grids. Adding a pole that changes sort order must
            // not cause all intervening grids to be retransmitted.
            int pairs = Math.Min(grids.Remove.Count, grids.Add.Count);
            for (int i = 0; i < pairs; i++)
            {
                int index = grids.Remove[i];
                Grid old = before.Grids[index], next = grids.Add[i];
                delta.Edit.Add(new GridEdit { Index = index, Local = next.Local,
                    Poles = Difference(old.Poles, next.Poles, string.CompareOrdinal),
                    Providers = Difference(old.Providers, next.Providers, string.CompareOrdinal),
                    Consumers = Difference(old.Consumers, next.Consumers, string.CompareOrdinal) });
            }
            grids.Remove.RemoveRange(0, pairs);
            grids.Add.RemoveRange(0, pairs);
            if (grids.Remove.Count == 0 && grids.Add.Count == 0) delta.Grids = null;
            return delta;
        }

        private static IEnumerable<NetMessage> GraphPackets(string owner, Projection peer, Graph source)
        {
            Graph view = Project(owner, source);
            string json = null;
            byte kind = 2;
            if (peer.Published != null)
            {
                GraphDelta delta = Delta(peer.Published, view, peer.Epoch);
                if (delta == null) yield break;
                json = JsonConvert.SerializeObject(delta, GraphJson);
                kind = 5;
            }
            // Even empty link records require more than 32 bytes on the wire.
            if (json == null || json.Length >= view.Links.Count * 32 + view.Grids.Count * 32)
            {
                string full = JsonConvert.SerializeObject(view, GraphJson);
                if (json == null || full.Length <= json.Length) { kind = 2; json = full; }
            }
            int chunks = (json.Length + ChunkCharacters - 1) / ChunkCharacters;
            if (chunks > MaxGraphChunks || peer.Epoch == int.MaxValue) throw new InvalidOperationException("电力拓扑过大");
            int epoch = peer.Epoch + 1;
            for (int index = 0; index < chunks; index++)
            {
                int start = index * ChunkCharacters;
                int length = Math.Min(ChunkCharacters, json.Length - start);
                yield return new NetMessage(StateMessage, new NetWriter().U8(kind).I32(epoch)
                    .U16((ushort)index).U16((ushort)chunks).Text(json.Substring(start, length)).Build(), owner);
            }
            peer.Published = view;
            peer.Epoch = epoch;
        }

        private static InvalidOperationException BadGraph()
        { return new InvalidOperationException("电力拓扑或差量基线无效"); }

        private static List<T> Merge<T>(List<T> source, Changes<T> diff, int limit)
        {
            if (diff == null) return source;
            if (diff.Remove == null || diff.Add == null || diff.Remove.Count > source.Count
                || source.Count - diff.Remove.Count + diff.Add.Count > limit) throw BadGraph();
            var result = new List<T>(source.Count - diff.Remove.Count + diff.Add.Count);
            int pos = 0;
            for (int i = 0; i < source.Count; i++)
                if (pos < diff.Remove.Count && diff.Remove[pos] == i) pos++;
                else result.Add(source[i]);
            if (pos != diff.Remove.Count) throw BadGraph();
            result.AddRange(diff.Add);
            return result;
        }

        private static List<string> MergeKeys(List<string> keys, Changes<string> diff)
        {
            if (diff == null) return keys;
            var result = Merge(keys, diff, MaximumStates);
            result.Sort(StringComparer.Ordinal);
            return result;
        }

        private static Graph MergeGraph(GraphDelta delta)
        {
            if (_guestGraph == null || delta == null || delta.Base != _guestEpoch
                || delta.Edit == null || delta.Edit.Count > _guestGraph.Grids.Count) throw BadGraph();
            var grids = new List<Grid>(_guestGraph.Grids);
            int previous = -1;
            foreach (GridEdit edit in delta.Edit)
            {
                if (edit == null || edit.Index <= previous || edit.Index >= grids.Count) throw BadGraph();
                previous = edit.Index;
                Grid old = grids[edit.Index];
                grids[edit.Index] = new Grid { Local = edit.Local,
                    Poles = MergeKeys(old.Poles, edit.Poles), Providers = MergeKeys(old.Providers, edit.Providers),
                    Consumers = MergeKeys(old.Consumers, edit.Consumers) };
            }
            if (delta.Grids != null && delta.Grids.Remove.Count > 0 && delta.Grids.Remove[0] <= previous) throw BadGraph();
            return new Graph { Grids = Merge(grids, delta.Grids, MaximumStates),
                Links = Merge(_guestGraph.Links, delta.Links, MaximumStates * 4) };
        }

        private static void ValidateKeys(List<string> keys)
        {
            if (keys == null || keys.Count > MaximumStates) throw BadGraph();
            string previous = null;
            foreach (string key in keys)
            {
                if (string.IsNullOrEmpty(key) || key.Length > 512 || string.CompareOrdinal(previous, key) >= 0)
                    throw BadGraph();
                previous = key;
            }
        }

        private static void ValidateGraph(Graph graph)
        {
            if (graph == null || graph.Grids == null || graph.Links == null
                || graph.Grids.Count > MaximumStates || graph.Links.Count > MaximumStates * 4) throw BadGraph();
            int members = 0;
            foreach (Grid grid in graph.Grids)
            {
                if (grid == null) throw BadGraph();
                ValidateKeys(grid.Poles); ValidateKeys(grid.Providers); ValidateKeys(grid.Consumers);
                int count = grid.Poles.Count + grid.Providers.Count + grid.Consumers.Count;
                if (count == 0 || (members += count) > MaximumStates * 4) throw BadGraph();
            }
            foreach (Link link in graph.Links)
                if (link == null || string.IsNullOrEmpty(link.PoleA) || link.PoleA.Length > 512
                    || link.PoleB == null || link.Consumer == null || link.PoleB.Length > 512 || link.Consumer.Length > 512
                    || link.PoleB.Length + link.Consumer.Length == 0) throw BadGraph();
            graph.Grids.Sort(CompareGrids);
            if (_guestGraph == null || !ReferenceEquals(graph.Links, _guestGraph.Links)) graph.Links.Sort(CompareLinks);
        }

        private static void ReceiveGraph(byte kind, NetReader reader)
        {
            int epoch = reader.I32(), index = reader.U16(), total = reader.U16();
            string chunk = reader.Text();
            if (epoch <= _guestEpoch || total == 0 || total > MaxGraphChunks || index >= total
                || chunk.Length == 0 || chunk.Length > ChunkCharacters || reader.HasMore()
                || kind == 5 && (_guestGraph == null || epoch != _guestEpoch + 1)) throw BadGraph();
            if (_assembly == null)
            {
                if (index != 0) throw BadGraph();
                _assembly = new GraphAssembly { Kind = kind, Epoch = epoch, Total = total };
            }
            if (_assembly.Epoch != epoch || _assembly.Kind != kind || _assembly.Total != total || _assembly.Next != index)
                throw BadGraph();
            _assembly.Text.Append(chunk);
            if (++_assembly.Next != total) return;
            string json = _assembly.Text.ToString();
            _assembly = null;
            Graph graph = kind == 2 ? JsonConvert.DeserializeObject<Graph>(json, GraphJson)
                : MergeGraph(JsonConvert.DeserializeObject<GraphDelta>(json, GraphJson));
            ValidateGraph(graph);
            _guestGraph = _pendingGraph = graph;
            _guestEpoch = epoch;
            MissingGraphKeys.Clear();
            _graphFailures = _graphProbes = 0; _graphRetryAt = 0f;
            RetryGraph();
        }
    }
}
