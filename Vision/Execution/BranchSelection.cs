using System;
using System.Collections.Generic;
using System.Linq;
using Vision.Graph;

namespace Vision.Execution
{
    /// <summary>
    /// Chọn nhánh theo "node đầu nhánh" (bảng FOV): chạy node đầu nhánh, mọi node phía sau nó (theo dây nối),
    /// và mọi node phía trước nó (nguồn dữ liệu: Camera Image, tiền xử lý...). Node phía trước dùng chung chỉ chạy một lần.
    /// </summary>
    public static class BranchSelection
    {
        /// <summary>Tập Id node được chạy khi chọn các node đầu nhánh này. Id không có trong đồ thị thì bỏ qua.</summary>
        public static HashSet<Guid> NodesToRun(IEnumerable<VisionNode> nodes, IEnumerable<Guid> starts)
        {
            var all = nodes.ToDictionary(n => n.Id);
            var startNodes = starts.Where(all.ContainsKey).Select(id => all[id]).ToList();

            var below = new HashSet<Guid>();
            var stack = new Stack<VisionNode>(startNodes);
            while (stack.Count > 0)                                   // phía sau: đi theo dây ra
            {
                var n = stack.Pop();
                if (!below.Add(n.Id)) continue;
                foreach (var port in n.Outputs)
                    foreach (var c in port.Connections)
                        stack.Push(c.To.Owner);
            }

            var result = new HashSet<Guid>(below);
            foreach (var n in below.Select(id => all[id]).ToList())   // phía trước: nguồn của mọi node sẽ chạy
                AddUpstream(n, result);
            return result;
        }

        /// <summary>Các node phía trước (nguồn) của một node, không gồm chính nó.</summary>
        public static HashSet<Guid> Upstream(VisionNode node)
        {
            var set = new HashSet<Guid>();
            AddUpstream(node, set);
            set.Remove(node.Id);
            return set;
        }

        /// <summary>Thêm node và mọi node phía trước nó (nguồn dữ liệu) vào tập cần chạy.</summary>
        private static void AddUpstream(VisionNode node, HashSet<Guid> set)
        {
            var stack = new Stack<VisionNode>();
            stack.Push(node);
            while (stack.Count > 0)
            {
                var n = stack.Pop();
                foreach (var port in n.Inputs)
                    if (port.Connection is { } c && set.Add(c.From.Owner.Id))
                        stack.Push(c.From.Owner);
            }
        }
    }
}
