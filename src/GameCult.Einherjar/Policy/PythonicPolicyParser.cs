using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Text;

namespace GameCult.Einherjar.Policy
{
    /// <summary>
    /// Indentation-scoped Pythonic policy DSL frontend that lowers human- and agent-authored
    /// policy text into <see cref="EinherjarPolicySpec"/> and delegates compilation solely to
    /// <see cref="EinherjarPolicyCompiler.TryCompile"/>.
    /// </summary>
    public static class PythonicPolicyParser
    {
        private readonly struct SourcePos
        {
            public readonly int Line;
            public readonly int Column;

            public SourcePos(int line, int column)
            {
                Line = line;
                Column = column;
            }
        }

        private sealed class LogicalLine
        {
            public readonly int Indent;
            public readonly int Line;
            public readonly int Column;
            public readonly string Text;
            public readonly int[] CharLines;
            public readonly int[] CharColumns;

            public LogicalLine(
                int indent,
                int line,
                int column,
                string text,
                int[] charLines,
                int[] charColumns)
            {
                Indent = indent;
                Line = line;
                Column = column;
                Text = text;
                CharLines = charLines;
                CharColumns = charColumns;
            }

            public SourcePos PosAt(int index)
            {
                if (CharLines.Length == 0)
                {
                    return new SourcePos(Line, Column);
                }
                int clamped = index < 0 ? 0 : (index >= CharLines.Length ? CharLines.Length - 1 : index);
                return new SourcePos(CharLines[clamped], CharColumns[clamped]);
            }
        }

        private enum BlockKind : byte
        {
            Root = 0,
            PolicyHeader = 1,
            Branch = 2
        }

        private sealed class BlockFrame
        {
            public readonly BlockKind Kind;
            public readonly int Indent;
            public readonly PolicyBranchSpec? Branch;
            public readonly string ScopePrefix;
            public readonly List<PolicyBranchSpec> Children = new List<PolicyBranchSpec>();
            public bool HasAction;
            public bool InIfChain;
            public bool SeenElse;
            public int IfChainCounter;
            public int ElifCounter;
            public readonly SourcePos HeaderPos;

            public BlockFrame(
                BlockKind kind,
                int indent,
                PolicyBranchSpec? branch,
                string scopePrefix,
                SourcePos headerPos)
            {
                Kind = kind;
                Indent = indent;
                Branch = branch;
                ScopePrefix = scopePrefix;
                HeaderPos = headerPos;
            }
        }

        /// <summary>
        /// Parses a Pythonic policy DSL string into an <see cref="EinherjarPolicySpec"/> without compiling bytecode.
        /// </summary>
        public static bool TryParse(
            string? source,
            out EinherjarPolicySpec spec,
            out PolicyCompileError error,
            SmartObjectOntology? ontology = null)
        {
            return TryParseInternal(source, ontology, out spec, out _, out _, out error);
        }

        /// <summary>
        /// Parses a Pythonic policy DSL string and compiles it to <see cref="CompiledPolicy"/>
        /// via <see cref="EinherjarPolicyCompiler.TryCompile"/>.
        /// </summary>
        public static bool TryCompile(
            string? source,
            out CompiledPolicy compiled,
            out PolicyCompileError error,
            SmartObjectOntology? ontology = null)
        {
            compiled = null!;
            if (!TryParseInternal(
                    source,
                    ontology,
                    out EinherjarPolicySpec spec,
                    out Dictionary<string, SourcePos> scopePositions,
                    out Dictionary<string, SourcePos[]> exprPosMaps,
                    out error))
            {
                return false;
            }

            if (!EinherjarPolicyCompiler.TryCompile(spec, out compiled, out PolicyCompileError compilerError))
            {
                error = AttachLineInfo(compilerError, scopePositions, exprPosMaps);
                return false;
            }

            error = default;
            return true;
        }

        private static PolicyCompileError AttachLineInfo(
            PolicyCompileError err,
            Dictionary<string, SourcePos> scopePositions,
            Dictionary<string, SourcePos[]> exprPosMaps)
        {
            if (err.Line > 0)
            {
                return err;
            }

            if (!string.IsNullOrEmpty(err.Scope))
            {
                if (exprPosMaps.TryGetValue(err.Scope, out SourcePos[]? posMap) && posMap.Length > 0)
                {
                    int idx = err.Offset < 0 ? 0 : (err.Offset >= posMap.Length ? posMap.Length - 1 : err.Offset);
                    SourcePos mapped = posMap[idx];
                    return new PolicyCompileError(err.Message, err.Scope, err.Offset, mapped.Line, mapped.Column);
                }

                if (scopePositions.TryGetValue(err.Scope, out SourcePos exact))
                {
                    int col = err.Offset >= 0 ? exact.Column + err.Offset : exact.Column;
                    return new PolicyCompileError(err.Message, err.Scope, err.Offset, exact.Line, col);
                }

                // Fallback to enclosing branch/var scope if e.g. branch[name].hysteresis.expr -> branch[name].hysteresis or branch[name]
                string scope = err.Scope;
                while (true)
                {
                    int dot = scope.LastIndexOf('.');
                    if (dot <= 0)
                    {
                        break;
                    }
                    scope = scope.Substring(0, dot);
                    if (scopePositions.TryGetValue(scope, out SourcePos parentPos))
                    {
                        return new PolicyCompileError(err.Message, err.Scope, err.Offset, parentPos.Line, parentPos.Column);
                    }
                }
            }

            return new PolicyCompileError(err.Message, err.Scope, err.Offset, 1, 1);
        }

        private static bool TryParseInternal(
            string? source,
            SmartObjectOntology? ontology,
            out EinherjarPolicySpec spec,
            out Dictionary<string, SourcePos> scopePositions,
            out Dictionary<string, SourcePos[]> exprPosMaps,
            out PolicyCompileError error)
        {
            spec = null!;
            scopePositions = new Dictionary<string, SourcePos>(StringComparer.Ordinal);
            exprPosMaps = new Dictionary<string, SourcePos[]>(StringComparer.Ordinal);

            if (string.IsNullOrWhiteSpace(source))
            {
                error = new PolicyCompileError("Policy source cannot be empty.", "policy", 0, 1, 1);
                return false;
            }

            if (!BuildLogicalLines(source!, out List<LogicalLine> lines, out error))
            {
                return false;
            }

            if (lines.Count == 0)
            {
                error = new PolicyCompileError("Policy source contains no statements.", "policy", 0, 1, 1);
                return false;
            }

            string? policyName = null;
            bool hasPolicyHeader = false;
            bool closedPolicyHeader = false;
            bool hasInterruptOnInitialTick = false;
            bool interruptOnInitialTick = false;

            var vars = new List<PolicyVarSpec>();
            var varNames = new HashSet<string>(StringComparer.Ordinal);
            var branchNames = new HashSet<string>(StringComparer.Ordinal);
            int totalBranches = 0;

            var stack = new List<BlockFrame>(6)
            {
                new BlockFrame(BlockKind.Root, indent: 0, branch: null, scopePrefix: string.Empty, new SourcePos(1, 1))
            };
            int indentUnit = 0;

            for (int lineIdx = 0; lineIdx < lines.Count; lineIdx++)
            {
                LogicalLine line = lines[lineIdx];
                BlockFrame top = stack[stack.Count - 1];

                if (line.Indent > top.Indent)
                {
                    error = new PolicyCompileError(
                        "Unexpected indentation.",
                        CurrentScope(top),
                        0,
                        line.Line,
                        1);
                    return false;
                }

                while (stack.Count > 1 && line.Indent < stack[stack.Count - 1].Indent)
                {
                    BlockFrame popped = stack[stack.Count - 1];
                    if (!FinalizePoppedFrame(popped, out error))
                    {
                        return false;
                    }
                    if (popped.Kind == BlockKind.PolicyHeader)
                    {
                        closedPolicyHeader = true;
                    }
                    stack.RemoveAt(stack.Count - 1);
                }

                top = stack[stack.Count - 1];
                if (line.Indent != top.Indent)
                {
                    error = new PolicyCompileError(
                        "Inconsistent dedent; does not match any outer indentation level.",
                        CurrentScope(top),
                        0,
                        line.Line,
                        1);
                    return false;
                }

                if (closedPolicyHeader && line.Indent == 0)
                {
                    error = new PolicyCompileError(
                        "Statements cannot appear at top level outside the 'policy' block.",
                        "policy",
                        0,
                        line.Line,
                        line.Column);
                    return false;
                }

                string text = line.Text;

                // Check for 'policy "name":' header
                if (IsKeywordPrefix(text, "policy"))
                {
                    if (hasPolicyHeader || top.Kind != BlockKind.Root || vars.Count > 0 || top.Children.Count > 0 || hasInterruptOnInitialTick)
                    {
                        error = new PolicyCompileError(
                            "'policy' header may only appear once as the first statement at top level.",
                            "policy",
                            0,
                            line.Line,
                            line.Column);
                        return false;
                    }

                    if (!ParsePolicyHeader(line, out policyName, out error))
                    {
                        return false;
                    }

                    hasPolicyHeader = true;
                    int nextIndent = PeekNextBlockIndent(lines, lineIdx, line.Indent, ref indentUnit, out bool okIndent, out error);
                    if (!okIndent)
                    {
                        return false;
                    }
                    stack.Add(new BlockFrame(BlockKind.PolicyHeader, nextIndent, branch: null, scopePrefix: string.Empty, new SourcePos(line.Line, line.Column)));
                    continue;
                }

                // Policy-scope settings and bare var assignments
                bool isPolicyScope = top.Kind == BlockKind.Root || top.Kind == BlockKind.PolicyHeader;

                if (IsKeywordPrefix(text, "rule"))
                {
                    if (top.HasAction)
                    {
                        error = new PolicyCompileError(
                            $"Branch '{top.Branch?.Name}' cannot specify both a leaf action and child rules.",
                            CurrentScope(top),
                            0,
                            line.Line,
                            line.Column);
                        return false;
                    }

                    top.InIfChain = false;
                    top.SeenElse = false;

                    int depth = CountBranchDepth(stack) + 1;
                    if (depth > PolicyExpressionCompiler.MaxNestingDepth)
                    {
                        error = new PolicyCompileError(
                            $"Branch nesting exceeds maximum depth of {PolicyExpressionCompiler.MaxNestingDepth}.",
                            CurrentScope(top),
                            0,
                            line.Line,
                            line.Column);
                        return false;
                    }

                    if (!ParseRuleHeader(line, out PolicyBranchSpec branchSpec, scopePositions, exprPosMaps, out error))
                    {
                        return false;
                    }

                    if (!branchNames.Add(branchSpec.Name))
                    {
                        error = new PolicyCompileError(
                            $"Duplicate branch name '{branchSpec.Name}'.",
                            $"branch[{branchSpec.Name}]",
                            0,
                            line.Line,
                            line.Column);
                        return false;
                    }

                    totalBranches++;
                    if (totalBranches > PolicyExpressionCompiler.MaxBranches)
                    {
                        error = new PolicyCompileError(
                            $"Policy exceeds maximum branch count of {PolicyExpressionCompiler.MaxBranches}.",
                            $"branch[{branchSpec.Name}]",
                            0,
                            line.Line,
                            line.Column);
                        return false;
                    }

                    top.Children.Add(branchSpec);
                    scopePositions[$"branch[{branchSpec.Name}]"] = new SourcePos(line.Line, line.Column);

                    int nextIndent = PeekNextBlockIndent(lines, lineIdx, line.Indent, ref indentUnit, out bool okIndent, out error);
                    if (!okIndent)
                    {
                        return false;
                    }
                    stack.Add(new BlockFrame(BlockKind.Branch, nextIndent, branchSpec, branchSpec.Name + ".", new SourcePos(line.Line, line.Column)));
                    continue;
                }

                if (IsKeywordPrefix(text, "if") || IsKeywordPrefix(text, "elif") || IsKeywordPrefix(text, "else"))
                {
                    if (top.HasAction)
                    {
                        error = new PolicyCompileError(
                            $"Branch '{top.Branch?.Name}' cannot specify both a leaf action and child 'if' branches.",
                            CurrentScope(top),
                            0,
                            line.Line,
                            line.Column);
                        return false;
                    }

                    bool isIf = IsKeywordPrefix(text, "if");
                    bool isElif = !isIf && IsKeywordPrefix(text, "elif");
                    bool isElse = !isIf && !isElif;

                    if (isIf)
                    {
                        top.InIfChain = true;
                        top.SeenElse = false;
                        top.ElifCounter = 0;
                    }
                    else
                    {
                        if (!top.InIfChain)
                        {
                            string kw = isElif ? "elif" : "else";
                            error = new PolicyCompileError(
                                $"'{kw}' without a preceding 'if' at the same indentation level.",
                                CurrentScope(top),
                                0,
                                line.Line,
                                line.Column);
                            return false;
                        }
                        if (top.SeenElse)
                        {
                            string kw = isElif ? "elif" : "else";
                            error = new PolicyCompileError(
                                $"'{kw}' cannot follow 'else'.",
                                CurrentScope(top),
                                0,
                                line.Line,
                                line.Column);
                            return false;
                        }
                    }

                    int depth = CountBranchDepth(stack) + 1;
                    if (depth > PolicyExpressionCompiler.MaxNestingDepth)
                    {
                        error = new PolicyCompileError(
                            $"Branch nesting exceeds maximum depth of {PolicyExpressionCompiler.MaxNestingDepth}.",
                            CurrentScope(top),
                            0,
                            line.Line,
                            line.Column);
                        return false;
                    }

                    string autoName;
                    string? whenExpr = null;
                    if (isIf)
                    {
                        autoName = AllocateAutoBranchName(top.ScopePrefix + "if_" + top.IfChainCounter.ToString(CultureInfo.InvariantCulture), branchNames);
                        if (!ParseIfHeader(line, "if", autoName, exprPosMaps, out whenExpr, out error))
                        {
                            return false;
                        }
                        top.IfChainCounter++;
                    }
                    else if (isElif)
                    {
                        int chainIdx = top.IfChainCounter - 1;
                        top.ElifCounter++;
                        autoName = AllocateAutoBranchName(
                            top.ScopePrefix + "elif_" + chainIdx.ToString(CultureInfo.InvariantCulture) + "_" + top.ElifCounter.ToString(CultureInfo.InvariantCulture),
                            branchNames);
                        if (!ParseIfHeader(line, "elif", autoName, exprPosMaps, out whenExpr, out error))
                        {
                            return false;
                        }
                    }
                    else
                    {
                        int chainIdx = top.IfChainCounter - 1;
                        autoName = AllocateAutoBranchName(
                            top.ScopePrefix + "else_" + chainIdx.ToString(CultureInfo.InvariantCulture),
                            branchNames);
                        if (!ParseElseHeader(line, autoName, out error))
                        {
                            return false;
                        }
                        top.SeenElse = true;
                        top.InIfChain = false;
                    }

                    totalBranches++;
                    if (totalBranches > PolicyExpressionCompiler.MaxBranches)
                    {
                        error = new PolicyCompileError(
                            $"Policy exceeds maximum branch count of {PolicyExpressionCompiler.MaxBranches}.",
                            $"branch[{autoName}]",
                            0,
                            line.Line,
                            line.Column);
                        return false;
                    }

                    var branchSpec = new PolicyBranchSpec
                    {
                        Name = autoName,
                        When = whenExpr
                    };

                    top.Children.Add(branchSpec);
                    scopePositions[$"branch[{autoName}]"] = new SourcePos(line.Line, line.Column);
                    if (whenExpr != null)
                    {
                        scopePositions[$"branch[{autoName}].when"] = new SourcePos(line.Line, line.Column);
                    }

                    int nextIndent = PeekNextBlockIndent(lines, lineIdx, line.Indent, ref indentUnit, out bool okIndent, out error);
                    if (!okIndent)
                    {
                        return false;
                    }
                    stack.Add(new BlockFrame(BlockKind.Branch, nextIndent, branchSpec, autoName + ".", new SourcePos(line.Line, line.Column)));
                    continue;
                }

                // Check for assignment: <ident> = <expr>
                if (TryFindAssignmentEquals(text, out int eqIndex))
                {
                    if (!isPolicyScope)
                    {
                        error = new PolicyCompileError(
                            "Variable assignments and settings are only allowed at policy scope, not inside a branch.",
                            CurrentScope(top),
                            0,
                            line.Line,
                            line.Column);
                        return false;
                    }

                    top.InIfChain = false;
                    top.SeenElse = false;

                    string lhs = text.Substring(0, eqIndex).Trim();
                    SourcePos lhsPos = line.PosAt(0);
                    string rhsRaw = text.Substring(eqIndex + 1).Trim();
                    int rhsStartInLine = eqIndex + 1;
                    while (rhsStartInLine < text.Length && text[rhsStartInLine] == ' ')
                    {
                        rhsStartInLine++;
                    }
                    SourcePos rhsPos = line.PosAt(rhsStartInLine < text.Length ? rhsStartInLine : eqIndex);

                    if (string.Equals(lhs, "interrupt_on_initial_tick", StringComparison.Ordinal))
                    {
                        if (hasInterruptOnInitialTick)
                        {
                            error = new PolicyCompileError(
                                "Duplicate 'interrupt_on_initial_tick' assignment.",
                                "policy",
                                0,
                                lhsPos.Line,
                                lhsPos.Column);
                            return false;
                        }
                        if (!TryParseBoolLiteral(rhsRaw, out interruptOnInitialTick))
                        {
                            error = new PolicyCompileError(
                                "'interrupt_on_initial_tick' must be True or False.",
                                "policy",
                                0,
                                rhsPos.Line,
                                rhsPos.Column);
                            return false;
                        }
                        hasInterruptOnInitialTick = true;
                        continue;
                    }

                    if (!PolicyExpressionCompiler.IsValidIdentifier(lhs))
                    {
                        error = new PolicyCompileError(
                            $"Invalid variable identifier '{lhs}'.",
                            $"vars[{lhs}]",
                            0,
                            lhsPos.Line,
                            lhsPos.Column);
                        return false;
                    }

                    if (IsPythonicPolicyKeyword(lhs) || PolicyExpressionCompiler.IsReservedKeywordOrNamespace(lhs))
                    {
                        error = new PolicyCompileError(
                            $"Variable '{lhs}' cannot shadow built-in keyword, function, or sensor namespace.",
                            $"vars[{lhs}]",
                            0,
                            lhsPos.Line,
                            lhsPos.Column);
                        return false;
                    }

                    if (!varNames.Add(lhs))
                    {
                        error = new PolicyCompileError(
                            $"Duplicate variable name '{lhs}'.",
                            $"vars[{lhs}]",
                            0,
                            lhsPos.Line,
                            lhsPos.Column);
                        return false;
                    }

                    if (vars.Count >= PolicyExpressionCompiler.MaxVars)
                    {
                        error = new PolicyCompileError(
                            $"Policy defines more than maximum {PolicyExpressionCompiler.MaxVars} vars.",
                            $"vars[{lhs}]",
                            0,
                            lhsPos.Line,
                            lhsPos.Column);
                        return false;
                    }

                    if (string.IsNullOrWhiteSpace(rhsRaw))
                    {
                        error = new PolicyCompileError(
                            $"Variable '{lhs}' requires a non-empty expression.",
                            $"vars[{lhs}]",
                            0,
                            rhsPos.Line,
                            rhsPos.Column);
                        return false;
                    }

                    if (!TryLowerExpression(line, rhsStartInLine, rhsRaw, $"vars[{lhs}]", exprPosMaps, out string loweredExpr, out error))
                    {
                        return false;
                    }

                    vars.Add(new PolicyVarSpec { Name = lhs, Expr = loweredExpr });
                    scopePositions[$"vars[{lhs}]"] = rhsPos;
                    continue;
                }

                // Must be a leaf action inside a Branch frame
                if (top.Kind != BlockKind.Branch || top.Branch == null)
                {
                    error = new PolicyCompileError(
                        $"Unexpected top-level statement '{TrimForError(text)}'. Expected 'policy', 'rule', 'if', or variable assignment.",
                        CurrentScope(top),
                        0,
                        line.Line,
                        line.Column);
                    return false;
                }

                if (top.Children.Count > 0)
                {
                    error = new PolicyCompileError(
                        $"Branch '{top.Branch.Name}' cannot specify both child branches and a leaf action.",
                        $"branch[{top.Branch.Name}]",
                        0,
                        line.Line,
                        line.Column);
                    return false;
                }

                if (top.HasAction)
                {
                    error = new PolicyCompileError(
                        $"Branch '{top.Branch.Name}' can contain only one leaf action.",
                        $"branch[{top.Branch.Name}]",
                        0,
                        line.Line,
                        line.Column);
                    return false;
                }

                if (!ParseLeafAction(line, $"branch[{top.Branch.Name}].action", ontology, out PolicyActionSpec action, out error))
                {
                    return false;
                }

                top.Branch.Action = action;
                top.HasAction = true;
            }

            while (stack.Count > 1)
            {
                BlockFrame popped = stack[stack.Count - 1];
                if (!FinalizePoppedFrame(popped, out error))
                {
                    return false;
                }
                stack.RemoveAt(stack.Count - 1);
            }

            IReadOnlyList<PolicyBranchSpec> rootBranches = stack[0].Children;

            if (rootBranches.Count == 0)
            {
                error = new PolicyCompileError(
                    "Policy must define at least one rule or 'if' branch.",
                    "policy",
                    0,
                    1,
                    1);
                return false;
            }

            spec = new EinherjarPolicySpec
            {
                Name = policyName,
                Vars = vars.Count > 0 ? vars : null,
                Branches = rootBranches,
                InterruptOnInitialTick = interruptOnInitialTick
            };
            error = default;
            return true;

            bool FinalizePoppedFrame(BlockFrame frame, out PolicyCompileError popError)
            {
                if (frame.Kind == BlockKind.PolicyHeader)
                {
                    // Transfer policy header's children to rootFrame
                    BlockFrame root = stack[0];
                    for (int i = 0; i < frame.Children.Count; i++)
                    {
                        root.Children.Add(frame.Children[i]);
                    }
                    popError = default;
                    return true;
                }

                if (frame.Kind == BlockKind.Branch && frame.Branch != null)
                {
                    if (!frame.HasAction && frame.Children.Count == 0)
                    {
                        popError = new PolicyCompileError(
                            $"Branch '{frame.Branch.Name}' must contain a leaf action or nested child branches.",
                            $"branch[{frame.Branch.Name}]",
                            0,
                            frame.HeaderPos.Line,
                            frame.HeaderPos.Column);
                        return false;
                    }
                    if (!frame.HasAction)
                    {
                        frame.Branch.Branches = frame.Children;
                    }
                }

                popError = default;
                return true;
            }
        }

        private static int CountBranchDepth(List<BlockFrame> stack)
        {
            int depth = 0;
            for (int i = 0; i < stack.Count; i++)
            {
                if (stack[i].Kind == BlockKind.Branch)
                {
                    depth++;
                }
            }
            return depth;
        }

        private static string CurrentScope(BlockFrame frame)
        {
            if (frame.Kind == BlockKind.Branch && frame.Branch != null)
            {
                return $"branch[{frame.Branch.Name}]";
            }
            return "policy";
        }

        private static int PeekNextBlockIndent(
            List<LogicalLine> lines,
            int currentIdx,
            int currentIndent,
            ref int indentUnit,
            out bool ok,
            out PolicyCompileError error)
        {
            if (currentIdx + 1 >= lines.Count)
            {
                LogicalLine cur = lines[currentIdx];
                error = new PolicyCompileError("Expected an indented block after ':'.", "policy", 0, cur.Line, cur.Column);
                ok = false;
                return 0;
            }

            LogicalLine next = lines[currentIdx + 1];
            if (next.Indent <= currentIndent)
            {
                error = new PolicyCompileError("Expected an indented block.", "policy", 0, next.Line, next.Column);
                ok = false;
                return 0;
            }

            int delta = next.Indent - currentIndent;
            if (indentUnit == 0)
            {
                if (delta != 2 && delta != 4)
                {
                    error = new PolicyCompileError(
                        $"Invalid indentation width of {delta} space(s); expected 2 or 4 spaces.",
                        "policy",
                        0,
                        next.Line,
                        1);
                    ok = false;
                    return 0;
                }
                indentUnit = delta;
            }
            else if (delta != indentUnit)
            {
                error = new PolicyCompileError(
                    $"Inconsistent indentation of {delta} space(s); expected {indentUnit} spaces.",
                    "policy",
                    0,
                    next.Line,
                    1);
                ok = false;
                return 0;
            }

            error = default;
            ok = true;
            return next.Indent;
        }

        private static string AllocateAutoBranchName(string candidate, HashSet<string> existing)
        {
            if (existing.Add(candidate))
            {
                return candidate;
            }
            int suffix = 1;
            while (true)
            {
                string next = candidate + "_" + suffix.ToString(CultureInfo.InvariantCulture);
                if (existing.Add(next))
                {
                    return next;
                }
                suffix++;
            }
        }

        private static bool BuildLogicalLines(
            string source,
            out List<LogicalLine> logicalLines,
            out PolicyCompileError error)
        {
            logicalLines = new List<LogicalLine>();

            // Split physical lines preserving 1-based line numbers
            var physLines = new List<(int LineNum, string Raw)>();
            int pos = 0;
            int lineNum = 1;
            int n = source.Length;
            while (pos <= n)
            {
                int nl = source.IndexOf('\n', pos);
                string raw;
                if (nl < 0)
                {
                    raw = source.Substring(pos);
                    physLines.Add((lineNum, raw));
                    break;
                }
                int len = nl - pos;
                if (len > 0 && source[pos + len - 1] == '\r')
                {
                    len--;
                }
                raw = source.Substring(pos, len);
                physLines.Add((lineNum, raw));
                pos = nl + 1;
                lineNum++;
            }

            bool continuing = false;
            int accIndent = 0;
            int accLine = 0;
            int accCol = 0;
            int parenDepth = 0;
            int bracketDepth = 0;
            var accText = new StringBuilder();
            var accLines = new List<int>();
            var accCols = new List<int>();

            for (int p = 0; p < physLines.Count; p++)
            {
                int ln = physLines[p].LineNum;
                string raw = physLines[p].Raw;

                // Scan leading whitespace first (reject tabs in indentation)
                int i = 0;
                while (i < raw.Length)
                {
                    char c = raw[i];
                    if (c == ' ')
                    {
                        i++;
                        continue;
                    }
                    if (c == '\t')
                    {
                        error = new PolicyCompileError(
                            "Tabs are not allowed in indentation; use 2 or 4 spaces.",
                            "policy",
                            i,
                            ln,
                            i + 1);
                        return false;
                    }
                    break;
                }

                // Blank or comment-only line
                if (i >= raw.Length || raw[i] == '#')
                {
                    continue;
                }

                int indent = i;
                int startCol = i + 1;

                // Strip comments outside string literals & validate no tabs outside strings
                int end = raw.Length;
                bool inStr = false;
                char strQuote = '\0';
                for (int j = i; j < raw.Length; j++)
                {
                    char c = raw[j];
                    if (inStr)
                    {
                        if (c == '\\')
                        {
                            j++;
                            continue;
                        }
                        if (c == strQuote)
                        {
                            inStr = false;
                        }
                        continue;
                    }

                    if (c == '\'' || c == '"')
                    {
                        inStr = true;
                        strQuote = c;
                        continue;
                    }
                    if (c == '\t')
                    {
                        error = new PolicyCompileError(
                            "Tabs are not allowed outside string literals; use spaces.",
                            "policy",
                            j,
                            ln,
                            j + 1);
                        return false;
                    }
                    if (c == '#')
                    {
                        end = j;
                        break;
                    }
                }

                while (end > i && raw[end - 1] == ' ')
                {
                    end--;
                }

                if (end <= i)
                {
                    continue;
                }

                if (!continuing)
                {
                    accIndent = indent;
                    accLine = ln;
                    accCol = startCol;
                    accText.Clear();
                    accLines.Clear();
                    accCols.Clear();
                    parenDepth = 0;
                    bracketDepth = 0;
                }
                else
                {
                    accText.Append(' ');
                    accLines.Add(ln);
                    accCols.Add(startCol);
                }

                inStr = false;
                strQuote = '\0';
                for (int j = i; j < end; j++)
                {
                    char c = raw[j];
                    accText.Append(c);
                    accLines.Add(ln);
                    accCols.Add(j + 1);

                    if (inStr)
                    {
                        if (c == '\\')
                        {
                            if (j + 1 < end)
                            {
                                j++;
                                accText.Append(raw[j]);
                                accLines.Add(ln);
                                accCols.Add(j + 1);
                            }
                            continue;
                        }
                        if (c == strQuote)
                        {
                            inStr = false;
                        }
                        continue;
                    }

                    if (c == '\'' || c == '"')
                    {
                        inStr = true;
                        strQuote = c;
                    }
                    else if (c == '(')
                    {
                        parenDepth++;
                    }
                    else if (c == ')' && parenDepth > 0)
                    {
                        parenDepth--;
                    }
                    else if (c == '[')
                    {
                        bracketDepth++;
                    }
                    else if (c == ']' && bracketDepth > 0)
                    {
                        bracketDepth--;
                    }
                }

                if (parenDepth > 0 || bracketDepth > 0)
                {
                    continuing = true;
                    continue;
                }

                continuing = false;
                logicalLines.Add(new LogicalLine(
                    accIndent,
                    accLine,
                    accCol,
                    accText.ToString(),
                    accLines.ToArray(),
                    accCols.ToArray()));
            }

            if (continuing)
            {
                error = new PolicyCompileError(
                    "Unclosed '(' or '[' before end of policy.",
                    "policy",
                    0,
                    accLine,
                    accCol);
                return false;
            }

            error = default;
            return true;
        }

        private static bool IsKeywordPrefix(string text, string keyword)
        {
            if (!text.StartsWith(keyword, StringComparison.Ordinal))
            {
                return false;
            }
            if (text.Length == keyword.Length)
            {
                return true;
            }
            char next = text[keyword.Length];
            return !IsIdentChar(next);
        }

        private static bool IsIdentChar(char c)
            => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_';

        private static bool IsPythonicPolicyKeyword(string ident)
        {
            switch (ident)
            {
                case "True":
                case "False":
                case "None":
                case "and":
                case "or":
                case "not":
                case "if":
                case "elif":
                case "else":
                case "rule":
                case "policy":
                    return true;
                default:
                    return false;
            }
        }

        private static bool ParsePolicyHeader(
            LogicalLine line,
            out string policyName,
            out PolicyCompileError error)
        {
            policyName = string.Empty;
            string text = line.Text;
            int idx = "policy".Length;
            while (idx < text.Length && text[idx] == ' ')
            {
                idx++;
            }

            if (idx >= text.Length || (text[idx] != '"' && text[idx] != '\''))
            {
                SourcePos p = line.PosAt(idx);
                error = new PolicyCompileError("Expected quoted policy name after 'policy'.", "policy", idx, p.Line, p.Column);
                return false;
            }

            if (!TryReadStringLiteral(text, ref idx, out policyName, out int strErrOffset, out string strErrMsg))
            {
                SourcePos p = line.PosAt(strErrOffset);
                error = new PolicyCompileError(strErrMsg, "policy", strErrOffset, p.Line, p.Column);
                return false;
            }

            while (idx < text.Length && text[idx] == ' ')
            {
                idx++;
            }

            if (idx >= text.Length || text[idx] != ':')
            {
                SourcePos p = line.PosAt(idx);
                error = new PolicyCompileError("Expected ':' after policy header.", "policy", idx, p.Line, p.Column);
                return false;
            }
            idx++;
            while (idx < text.Length && text[idx] == ' ')
            {
                idx++;
            }

            if (idx < text.Length)
            {
                SourcePos p = line.PosAt(idx);
                error = new PolicyCompileError("Unexpected trailing tokens after ':' in policy header.", "policy", idx, p.Line, p.Column);
                return false;
            }

            error = default;
            return true;
        }

        private static bool ParseIfHeader(
            LogicalLine line,
            string keyword,
            string branchName,
            Dictionary<string, SourcePos[]> exprPosMaps,
            out string whenExpr,
            out PolicyCompileError error)
        {
            whenExpr = string.Empty;
            string text = line.Text;
            int idx = keyword.Length;
            while (idx < text.Length && text[idx] == ' ')
            {
                idx++;
            }

            int colonIdx = FindTrailingColon(text);
            if (colonIdx < 0)
            {
                SourcePos p = line.PosAt(text.Length - 1);
                error = new PolicyCompileError($"Expected ':' at end of '{keyword}' condition.", $"branch[{branchName}]", text.Length - 1, p.Line, p.Column);
                return false;
            }

            if (colonIdx <= idx)
            {
                SourcePos p = line.PosAt(colonIdx);
                error = new PolicyCompileError($"'{keyword}' requires a condition expression before ':'.", $"branch[{branchName}].when", colonIdx, p.Line, p.Column);
                return false;
            }

            string condRaw = text.Substring(idx, colonIdx - idx).Trim();
            if (string.IsNullOrWhiteSpace(condRaw))
            {
                SourcePos p = line.PosAt(idx);
                error = new PolicyCompileError($"'{keyword}' condition cannot be empty.", $"branch[{branchName}].when", idx, p.Line, p.Column);
                return false;
            }

            if (!TryLowerExpression(line, idx, condRaw, $"branch[{branchName}].when", exprPosMaps, out whenExpr, out error))
            {
                return false;
            }

            return true;
        }

        private static bool ParseElseHeader(
            LogicalLine line,
            string branchName,
            out PolicyCompileError error)
        {
            string text = line.Text;
            int idx = "else".Length;
            while (idx < text.Length && text[idx] == ' ')
            {
                idx++;
            }
            if (idx >= text.Length || text[idx] != ':')
            {
                SourcePos p = line.PosAt(idx);
                error = new PolicyCompileError("Expected ':' after 'else'.", $"branch[{branchName}]", idx, p.Line, p.Column);
                return false;
            }
            idx++;
            while (idx < text.Length && text[idx] == ' ')
            {
                idx++;
            }
            if (idx < text.Length)
            {
                SourcePos p = line.PosAt(idx);
                error = new PolicyCompileError("Unexpected tokens after 'else:'.", $"branch[{branchName}]", idx, p.Line, p.Column);
                return false;
            }
            error = default;
            return true;
        }

        private static bool ParseRuleHeader(
            LogicalLine line,
            out PolicyBranchSpec branch,
            Dictionary<string, SourcePos> scopePositions,
            Dictionary<string, SourcePos[]> exprPosMaps,
            out PolicyCompileError error)
        {
            branch = null!;
            string text = line.Text;
            int idx = "rule".Length;
            while (idx < text.Length && text[idx] == ' ')
            {
                idx++;
            }

            if (idx >= text.Length)
            {
                SourcePos p = line.PosAt(idx);
                error = new PolicyCompileError("Expected branch name after 'rule'.", "policy", idx, p.Line, p.Column);
                return false;
            }

            string name;
            if (text[idx] == '"' || text[idx] == '\'')
            {
                if (!TryReadStringLiteral(text, ref idx, out name, out int strErr, out string strMsg))
                {
                    SourcePos p = line.PosAt(strErr);
                    error = new PolicyCompileError(strMsg, "policy", strErr, p.Line, p.Column);
                    return false;
                }
            }
            else
            {
                int nameStart = idx;
                while (idx < text.Length && IsIdentChar(text[idx]))
                {
                    idx++;
                }
                if (idx == nameStart)
                {
                    SourcePos p = line.PosAt(idx);
                    error = new PolicyCompileError("Expected branch identifier after 'rule'.", "policy", idx, p.Line, p.Column);
                    return false;
                }
                name = text.Substring(nameStart, idx - nameStart);
            }

            if (string.IsNullOrWhiteSpace(name))
            {
                SourcePos p = line.PosAt(idx);
                error = new PolicyCompileError("Rule branch name cannot be empty.", "policy", idx, p.Line, p.Column);
                return false;
            }
            name = name.Trim();

            string branchScope = $"branch[{name}]";

            while (idx < text.Length && text[idx] == ' ')
            {
                idx++;
            }

            string? argsSlice = null;
            int argsStartOffset = idx;
            if (idx < text.Length && text[idx] == '(')
            {
                int closeParen = FindMatchingClose(text, idx, '(', ')');
                if (closeParen < 0)
                {
                    SourcePos p = line.PosAt(idx);
                    error = new PolicyCompileError("Unclosed '(' in rule header.", branchScope, idx, p.Line, p.Column);
                    return false;
                }
                argsStartOffset = idx + 1;
                argsSlice = text.Substring(argsStartOffset, closeParen - argsStartOffset);
                idx = closeParen + 1;
                while (idx < text.Length && text[idx] == ' ')
                {
                    idx++;
                }
            }

            if (idx >= text.Length || text[idx] != ':')
            {
                SourcePos p = line.PosAt(idx);
                error = new PolicyCompileError($"Expected ':' at end of rule '{name}'.", branchScope, idx, p.Line, p.Column);
                return false;
            }
            idx++;
            while (idx < text.Length && text[idx] == ' ')
            {
                idx++;
            }
            if (idx < text.Length)
            {
                SourcePos p = line.PosAt(idx);
                error = new PolicyCompileError($"Unexpected trailing tokens after ':' in rule '{name}'.", branchScope, idx, p.Line, p.Column);
                return false;
            }

            branch = new PolicyBranchSpec { Name = name };
            if (argsSlice != null && !string.IsNullOrWhiteSpace(argsSlice))
            {
                if (!SplitTopLevelArgs(argsSlice, argsStartOffset, line, branchScope, out List<ArgSlice> args, out error))
                {
                    return false;
                }

                bool seenWhen = false;
                bool seenHyst = false;
                bool seenDwell = false;
                bool seenCooldown = false;
                bool seenInterrupt = false;
                bool seenPinned = false;

                for (int a = 0; a < args.Count; a++)
                {
                    ArgSlice arg = args[a];
                    if (arg.Key == null)
                    {
                        // Allow bare hysteresis(expr, e, x) call syntax inside rule(...)
                        string rawArg = arg.Value.Trim();
                        if (rawArg.StartsWith("hysteresis", StringComparison.Ordinal) &&
                            rawArg.Length > "hysteresis".Length)
                        {
                            int afterKw = "hysteresis".Length;
                            while (afterKw < rawArg.Length && rawArg[afterKw] == ' ')
                            {
                                afterKw++;
                            }
                            if (afterKw < rawArg.Length && rawArg[afterKw] == '(')
                            {
                                if (seenHyst)
                                {
                                    error = new PolicyCompileError("Duplicate 'hysteresis' argument.", $"{branchScope}.hysteresis", arg.ValueOffset, arg.ValuePos.Line, arg.ValuePos.Column);
                                    return false;
                                }
                                if (!ParseHysteresisValue(rawArg, arg.ValueOffset, line, branchScope, exprPosMaps, out PolicyHysteresisSpec hystSpec, out error))
                                {
                                    return false;
                                }
                                branch.Hysteresis = hystSpec;
                                scopePositions[$"{branchScope}.hysteresis"] = arg.ValuePos;
                                scopePositions[$"{branchScope}.hysteresis.expr"] = arg.ValuePos;
                                seenHyst = true;
                                continue;
                            }
                        }

                        error = new PolicyCompileError(
                            $"Rule '{name}' unexpected positional argument '{arg.Value}'; expected keyword arguments (when=, hysteresis=, min_dwell=, cooldown=, interrupt=, pinned=).",
                            branchScope,
                            arg.ValueOffset,
                            arg.ValuePos.Line,
                            arg.ValuePos.Column);
                        return false;
                    }

                    switch (arg.Key)
                    {
                        case "when":
                            if (seenWhen)
                            {
                                error = new PolicyCompileError("Duplicate 'when' argument.", $"{branchScope}.when", arg.KeyOffset, arg.KeyPos.Line, arg.KeyPos.Column);
                                return false;
                            }
                            if (string.IsNullOrWhiteSpace(arg.Value))
                            {
                                error = new PolicyCompileError("Branch 'when' expression cannot be empty.", $"{branchScope}.when", arg.ValueOffset, arg.ValuePos.Line, arg.ValuePos.Column);
                                return false;
                            }
                            if (!TryLowerExpression(line, arg.ValueOffset, arg.Value, $"{branchScope}.when", exprPosMaps, out string loweredWhen, out error))
                            {
                                return false;
                            }
                            branch.When = loweredWhen;
                            scopePositions[$"{branchScope}.when"] = arg.ValuePos;
                            seenWhen = true;
                            break;

                        case "hysteresis":
                            if (seenHyst)
                            {
                                error = new PolicyCompileError("Duplicate 'hysteresis' argument.", $"{branchScope}.hysteresis", arg.KeyOffset, arg.KeyPos.Line, arg.KeyPos.Column);
                                return false;
                            }
                            if (!ParseHysteresisValue(arg.Value, arg.ValueOffset, line, branchScope, exprPosMaps, out PolicyHysteresisSpec hyst, out error))
                            {
                                return false;
                            }
                            branch.Hysteresis = hyst;
                            scopePositions[$"{branchScope}.hysteresis"] = arg.ValuePos;
                            scopePositions[$"{branchScope}.hysteresis.expr"] = arg.ValuePos;
                            seenHyst = true;
                            break;

                        case "min_dwell":
                        case "min_dwell_s":
                            if (seenDwell)
                            {
                                error = new PolicyCompileError("Duplicate 'min_dwell' / 'min_dwell_s' argument.", branchScope, arg.KeyOffset, arg.KeyPos.Line, arg.KeyPos.Column);
                                return false;
                            }
                            if (!TryParseFloatLiteral(arg.Value, out float minDwell))
                            {
                                error = new PolicyCompileError($"Invalid float value '{arg.Value}' for '{arg.Key}'.", branchScope, arg.ValueOffset, arg.ValuePos.Line, arg.ValuePos.Column);
                                return false;
                            }
                            branch.MinDwellSec = minDwell;
                            seenDwell = true;
                            break;

                        case "cooldown":
                        case "cooldown_s":
                            if (seenCooldown)
                            {
                                error = new PolicyCompileError("Duplicate 'cooldown' / 'cooldown_s' argument.", branchScope, arg.KeyOffset, arg.KeyPos.Line, arg.KeyPos.Column);
                                return false;
                            }
                            if (!TryParseFloatLiteral(arg.Value, out float cooldown))
                            {
                                error = new PolicyCompileError($"Invalid float value '{arg.Value}' for '{arg.Key}'.", branchScope, arg.ValueOffset, arg.ValuePos.Line, arg.ValuePos.Column);
                                return false;
                            }
                            branch.CooldownSec = cooldown;
                            seenCooldown = true;
                            break;

                        case "interrupt":
                            if (seenInterrupt)
                            {
                                error = new PolicyCompileError("Duplicate 'interrupt' argument.", branchScope, arg.KeyOffset, arg.KeyPos.Line, arg.KeyPos.Column);
                                return false;
                            }
                            if (!TryParseBoolLiteral(arg.Value, out bool interrupt))
                            {
                                error = new PolicyCompileError($"'{arg.Key}' must be True or False.", branchScope, arg.ValueOffset, arg.ValuePos.Line, arg.ValuePos.Column);
                                return false;
                            }
                            branch.Interrupt = interrupt;
                            seenInterrupt = true;
                            break;

                        case "pinned":
                        case "pinned_handle":
                            if (seenPinned)
                            {
                                error = new PolicyCompileError("Duplicate 'pinned' / 'pinned_handle' argument.", branchScope, arg.KeyOffset, arg.KeyPos.Line, arg.KeyPos.Column);
                                return false;
                            }
                            if (!TryParseUlongLiteral(arg.Value, out ulong pinnedHandle))
                            {
                                error = new PolicyCompileError($"Invalid handle '{arg.Value}' for '{arg.Key}'.", branchScope, arg.ValueOffset, arg.ValuePos.Line, arg.ValuePos.Column);
                                return false;
                            }
                            branch.PinnedHandle = pinnedHandle;
                            seenPinned = true;
                            break;

                        default:
                            error = new PolicyCompileError(
                                $"Unknown rule argument '{arg.Key}'.",
                                branchScope,
                                arg.KeyOffset,
                                arg.KeyPos.Line,
                                arg.KeyPos.Column);
                            return false;
                    }
                }
            }

            error = default;
            return true;
        }

        private static bool ParseHysteresisValue(
            string rawValue,
            int baseOffset,
            LogicalLine line,
            string branchScope,
            Dictionary<string, SourcePos[]> exprPosMaps,
            out PolicyHysteresisSpec hyst,
            out PolicyCompileError error)
        {
            hyst = null!;
            string hystScope = $"{branchScope}.hysteresis";
            string trimmed = rawValue.Trim();
            int leadingWs = rawValue.Length - rawValue.TrimStart().Length;
            int innerBase = baseOffset + leadingWs;

            if (trimmed.StartsWith("hysteresis", StringComparison.Ordinal))
            {
                int k = "hysteresis".Length;
                while (k < trimmed.Length && trimmed[k] == ' ')
                {
                    k++;
                }
                if (k >= trimmed.Length || trimmed[k] != '(')
                {
                    SourcePos p = line.PosAt(innerBase);
                    error = new PolicyCompileError("Expected '(' after 'hysteresis'.", hystScope, innerBase, p.Line, p.Column);
                    return false;
                }
                trimmed = trimmed.Substring(k);
                innerBase += k;
            }

            if (trimmed.Length < 2 || trimmed[0] != '(' || trimmed[trimmed.Length - 1] != ')')
            {
                SourcePos p = line.PosAt(innerBase);
                error = new PolicyCompileError("Hysteresis must be '(expr, enter=f, exit=f)' or 'hysteresis(expr, e, x)'.", hystScope, innerBase, p.Line, p.Column);
                return false;
            }

            string inner = trimmed.Substring(1, trimmed.Length - 2);
            if (!SplitTopLevelArgs(inner, innerBase + 1, line, hystScope, out List<ArgSlice> parts, out error))
            {
                return false;
            }

            if (parts.Count != 3)
            {
                SourcePos p = line.PosAt(innerBase);
                error = new PolicyCompileError($"Hysteresis requires 3 arguments (expr, enter, exit), got {parts.Count}.", hystScope, innerBase, p.Line, p.Column);
                return false;
            }

            string? exprText = null;
            int exprOffset = 0;
            float? enter = null;
            float? exit = null;
            bool seenKw = false;

            for (int i = 0; i < parts.Count; i++)
            {
                ArgSlice part = parts[i];
                if (part.Key == null)
                {
                    if (seenKw)
                    {
                        error = new PolicyCompileError("Positional argument cannot follow keyword argument in hysteresis.", hystScope, part.ValueOffset, part.ValuePos.Line, part.ValuePos.Column);
                        return false;
                    }
                    if (i == 0)
                    {
                        exprText = part.Value;
                        exprOffset = part.ValueOffset;
                    }
                    else if (i == 1)
                    {
                        if (!TryParseFloatLiteral(part.Value, out float eVal))
                        {
                            error = new PolicyCompileError($"Invalid enter threshold '{part.Value}'.", hystScope, part.ValueOffset, part.ValuePos.Line, part.ValuePos.Column);
                            return false;
                        }
                        enter = eVal;
                    }
                    else
                    {
                        if (!TryParseFloatLiteral(part.Value, out float xVal))
                        {
                            error = new PolicyCompileError($"Invalid exit threshold '{part.Value}'.", hystScope, part.ValueOffset, part.ValuePos.Line, part.ValuePos.Column);
                            return false;
                        }
                        exit = xVal;
                    }
                }
                else
                {
                    seenKw = true;
                    switch (part.Key)
                    {
                        case "expr":
                            if (exprText != null)
                            {
                                error = new PolicyCompileError("Duplicate 'expr' in hysteresis.", hystScope, part.KeyOffset, part.KeyPos.Line, part.KeyPos.Column);
                                return false;
                            }
                            exprText = part.Value;
                            exprOffset = part.ValueOffset;
                            break;
                        case "enter":
                            if (enter.HasValue)
                            {
                                error = new PolicyCompileError("Duplicate 'enter' in hysteresis.", hystScope, part.KeyOffset, part.KeyPos.Line, part.KeyPos.Column);
                                return false;
                            }
                            if (!TryParseFloatLiteral(part.Value, out float eVal))
                            {
                                error = new PolicyCompileError($"Invalid enter threshold '{part.Value}'.", hystScope, part.ValueOffset, part.ValuePos.Line, part.ValuePos.Column);
                                return false;
                            }
                            enter = eVal;
                            break;
                        case "exit":
                            if (exit.HasValue)
                            {
                                error = new PolicyCompileError("Duplicate 'exit' in hysteresis.", hystScope, part.KeyOffset, part.KeyPos.Line, part.KeyPos.Column);
                                return false;
                            }
                            if (!TryParseFloatLiteral(part.Value, out float xVal))
                            {
                                error = new PolicyCompileError($"Invalid exit threshold '{part.Value}'.", hystScope, part.ValueOffset, part.ValuePos.Line, part.ValuePos.Column);
                                return false;
                            }
                            exit = xVal;
                            break;
                        default:
                            error = new PolicyCompileError($"Unknown hysteresis argument '{part.Key}'.", hystScope, part.KeyOffset, part.KeyPos.Line, part.KeyPos.Column);
                            return false;
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(exprText) || !enter.HasValue || !exit.HasValue)
            {
                SourcePos p = line.PosAt(innerBase);
                error = new PolicyCompileError("Hysteresis requires expr, enter, and exit.", hystScope, innerBase, p.Line, p.Column);
                return false;
            }

            if (!TryLowerExpression(line, exprOffset, exprText!, $"{hystScope}.expr", exprPosMaps, out string loweredHystExpr, out error))
            {
                return false;
            }

            hyst = new PolicyHysteresisSpec
            {
                Expr = loweredHystExpr,
                Enter = enter.Value,
                Exit = exit.Value
            };
            error = default;
            return true;
        }

        private static bool ParseLeafAction(
            LogicalLine line,
            string scope,
            SmartObjectOntology? ontology,
            out PolicyActionSpec action,
            out PolicyCompileError error)
        {
            action = null!;
            string text = line.Text;
            int idx = 0;
            while (idx < text.Length && IsIdentChar(text[idx]))
            {
                idx++;
            }
            if (idx == 0)
            {
                SourcePos p = line.PosAt(0);
                error = new PolicyCompileError($"Expected leaf action call, got '{TrimForError(text)}'.", scope, 0, p.Line, p.Column);
                return false;
            }

            string actionName = text.Substring(0, idx);
            if (!TryMapActionKind(actionName, out TacticalIntentKind kind))
            {
                SourcePos p = line.PosAt(0);
                error = new PolicyCompileError($"Unknown leaf action '{actionName}'.", scope, 0, p.Line, p.Column);
                return false;
            }

            int afterName = idx;
            while (afterName < text.Length && text[afterName] == ' ')
            {
                afterName++;
            }

            if (afterName >= text.Length || text[afterName] != '(')
            {
                SourcePos p = line.PosAt(afterName);
                error = new PolicyCompileError($"Expected '(' after action '{actionName}'.", scope, afterName, p.Line, p.Column);
                return false;
            }

            int closeParen = FindMatchingClose(text, afterName, '(', ')');
            if (closeParen < 0)
            {
                SourcePos p = line.PosAt(afterName);
                error = new PolicyCompileError($"Unclosed '(' in action '{actionName}'.", scope, afterName, p.Line, p.Column);
                return false;
            }

            int tail = closeParen + 1;
            while (tail < text.Length && text[tail] == ' ')
            {
                tail++;
            }
            if (tail < text.Length)
            {
                SourcePos p = line.PosAt(tail);
                error = new PolicyCompileError($"Unexpected trailing tokens after action '{actionName}(...)'.", scope, tail, p.Line, p.Column);
                return false;
            }

            string argsSlice = text.Substring(afterName + 1, closeParen - afterName - 1);
            var args = new List<ArgSlice>();
            if (!string.IsNullOrWhiteSpace(argsSlice))
            {
                if (!SplitTopLevelArgs(argsSlice, afterName + 1, line, scope, out args, out error))
                {
                    return false;
                }
            }

            // Initialize kind-appropriate defaults matching PolicyActionSpec factories
            action = new PolicyActionSpec
            {
                Kind = kind,
                SpeedScale = kind == TacticalIntentKind.Hold ? 0f : 1f
            };
            if (kind == TacticalIntentKind.LootNearest)
            {
                action.Target = PolicyTargetBinding.NearestLoot;
                action.LootFilter = EinheriLootFilter.Any;
            }
            else if (kind == TacticalIntentKind.RetreatAndRepair)
            {
                action.Target = PolicyTargetBinding.NearestRepair;
                action.LootFilter = EinheriLootFilter.Repair;
            }

            RawOverrideBuilder rawBuilder = default;

            bool seenTargetSlot = false;
            bool seenTargetHandle = false;
            bool seenPosition = false;
            bool seenSecondaryPosition = false;
            bool seenDesiredRange = false;
            bool seenRangeRatio = false;
            bool seenSpeedScale = false;
            bool seenSideSign = false;
            bool seenFirePolicy = false;
            bool seenLootFilter = false;
            bool seenAffordance = false;
            bool seenReasonCode = false;

            bool seenKeyword = false;

            for (int a = 0; a < args.Count; a++)
            {
                ArgSlice arg = args[a];
                string paramName;
                if (arg.Key == null)
                {
                    if (seenKeyword)
                    {
                        error = new PolicyCompileError("Positional argument cannot follow keyword argument.", scope, arg.ValueOffset, arg.ValuePos.Line, arg.ValuePos.Column);
                        return false;
                    }
                    if (!TryGetPositionalParamName(kind, a, out paramName))
                    {
                        error = new PolicyCompileError($"Too many positional arguments for action '{actionName}'.", scope, arg.ValueOffset, arg.ValuePos.Line, arg.ValuePos.Column);
                        return false;
                    }
                }
                else
                {
                    seenKeyword = true;
                    paramName = arg.Key;
                }

                switch (paramName)
                {
                    case "target":
                        if (seenTargetSlot)
                        {
                            error = new PolicyCompileError("Duplicate 'target' argument.", scope, arg.ValueOffset, arg.ValuePos.Line, arg.ValuePos.Column);
                            return false;
                        }
                        if (seenTargetHandle)
                        {
                            error = new PolicyCompileError("Action cannot specify both 'target' and 'target_handle'.", scope, arg.ValueOffset, arg.ValuePos.Line, arg.ValuePos.Column);
                            return false;
                        }
                        if (!TryParseTargetBinding(arg.Value, out PolicyTargetBinding targetBinding, out string? targetErr))
                        {
                            error = new PolicyCompileError(targetErr!, scope, arg.ValueOffset, arg.ValuePos.Line, arg.ValuePos.Column);
                            return false;
                        }
                        action.Target = targetBinding;
                        seenTargetSlot = true;
                        break;

                    case "target_handle":
                        if (seenTargetHandle)
                        {
                            error = new PolicyCompileError("Duplicate 'target_handle' argument.", scope, arg.ValueOffset, arg.ValuePos.Line, arg.ValuePos.Column);
                            return false;
                        }
                        if (seenTargetSlot)
                        {
                            error = new PolicyCompileError("Action cannot specify both 'target' and 'target_handle'.", scope, arg.ValueOffset, arg.ValuePos.Line, arg.ValuePos.Column);
                            return false;
                        }
                        if (!TryParseUlongLiteral(arg.Value, out ulong th))
                        {
                            error = new PolicyCompileError($"Invalid target_handle '{arg.Value}'.", scope, arg.ValueOffset, arg.ValuePos.Line, arg.ValuePos.Column);
                            return false;
                        }
                        action.Target = PolicyTargetBinding.Handle(th);
                        seenTargetHandle = true;
                        break;

                    case "position":
                    case "pos":
                    case "destination":
                    case "look_at":
                    case "safe_position":
                    case "fallback_position":
                        if (seenPosition)
                        {
                            error = new PolicyCompileError("Duplicate position argument.", scope, arg.ValueOffset, arg.ValuePos.Line, arg.ValuePos.Column);
                            return false;
                        }
                        if (IsNoneLiteral(arg.Value))
                        {
                            action.Position = Vector3.Zero;
                            action.HasPosition = false;
                        }
                        else if (!TryParseVector3Literal(arg.Value, out Vector3 vec3, out string? vecErr))
                        {
                            error = new PolicyCompileError(vecErr!, scope, arg.ValueOffset, arg.ValuePos.Line, arg.ValuePos.Column);
                            return false;
                        }
                        else
                        {
                            action.Position = vec3;
                            action.HasPosition = true;
                        }
                        seenPosition = true;
                        break;

                    case "secondary_position":
                    case "secondary_pos":
                        if (seenSecondaryPosition)
                        {
                            error = new PolicyCompileError("Duplicate 'secondary_position' argument.", scope, arg.ValueOffset, arg.ValuePos.Line, arg.ValuePos.Column);
                            return false;
                        }
                        if (IsNoneLiteral(arg.Value))
                        {
                            action.SecondaryPosition = Vector3.Zero;
                            action.HasSecondaryPosition = false;
                        }
                        else if (!TryParseVector3Literal(arg.Value, out Vector3 vec3s, out string? vecErrs))
                        {
                            error = new PolicyCompileError(vecErrs!, scope, arg.ValueOffset, arg.ValuePos.Line, arg.ValuePos.Column);
                            return false;
                        }
                        else
                        {
                            action.SecondaryPosition = vec3s;
                            action.HasSecondaryPosition = true;
                        }
                        seenSecondaryPosition = true;
                        break;

                    case "desired_range":
                    case "range":
                        if (seenDesiredRange)
                        {
                            error = new PolicyCompileError("Duplicate 'desired_range' argument.", scope, arg.ValueOffset, arg.ValuePos.Line, arg.ValuePos.Column);
                            return false;
                        }
                        if (!TryParseFloatLiteral(arg.Value, out float dr))
                        {
                            error = new PolicyCompileError($"Invalid desired_range '{arg.Value}'.", scope, arg.ValueOffset, arg.ValuePos.Line, arg.ValuePos.Column);
                            return false;
                        }
                        action.DesiredRange = dr;
                        seenDesiredRange = true;
                        break;

                    case "range_ratio":
                        if (seenRangeRatio)
                        {
                            error = new PolicyCompileError("Duplicate 'range_ratio' argument.", scope, arg.ValueOffset, arg.ValuePos.Line, arg.ValuePos.Column);
                            return false;
                        }
                        if (!TryParseFloatLiteral(arg.Value, out float rr))
                        {
                            error = new PolicyCompileError($"Invalid range_ratio '{arg.Value}'.", scope, arg.ValueOffset, arg.ValuePos.Line, arg.ValuePos.Column);
                            return false;
                        }
                        action.RangeRatio = rr;
                        seenRangeRatio = true;
                        break;

                    case "speed_scale":
                    case "speed_bias":
                    case "speed":
                        if (seenSpeedScale)
                        {
                            error = new PolicyCompileError("Duplicate 'speed_scale' argument.", scope, arg.ValueOffset, arg.ValuePos.Line, arg.ValuePos.Column);
                            return false;
                        }
                        if (!TryParseFloatLiteral(arg.Value, out float ss))
                        {
                            error = new PolicyCompileError($"Invalid speed_scale '{arg.Value}'.", scope, arg.ValueOffset, arg.ValuePos.Line, arg.ValuePos.Column);
                            return false;
                        }
                        action.SpeedScale = ss;
                        seenSpeedScale = true;
                        break;

                    case "side_sign":
                        if (seenSideSign)
                        {
                            error = new PolicyCompileError("Duplicate 'side_sign' argument.", scope, arg.ValueOffset, arg.ValuePos.Line, arg.ValuePos.Column);
                            return false;
                        }
                        if (!TryParseFloatLiteral(arg.Value, out float sign))
                        {
                            error = new PolicyCompileError($"Invalid side_sign '{arg.Value}'.", scope, arg.ValueOffset, arg.ValuePos.Line, arg.ValuePos.Column);
                            return false;
                        }
                        action.SideSign = sign;
                        seenSideSign = true;
                        break;

                    case "fire_policy":
                        if (seenFirePolicy)
                        {
                            error = new PolicyCompileError("Duplicate 'fire_policy' argument.", scope, arg.ValueOffset, arg.ValuePos.Line, arg.ValuePos.Column);
                            return false;
                        }
                        if (IsNoneLiteral(arg.Value))
                        {
                            action.FirePolicy = null;
                        }
                        else if (!TryParseFlexibleEnum(UnquoteOptional(arg.Value), allowFlags: false, out EinheriFirePolicy fp))
                        {
                            error = new PolicyCompileError($"Unknown fire_policy '{arg.Value}'.", scope, arg.ValueOffset, arg.ValuePos.Line, arg.ValuePos.Column);
                            return false;
                        }
                        else
                        {
                            action.FirePolicy = fp;
                        }
                        seenFirePolicy = true;
                        break;

                    case "loot_filter":
                    case "filter":
                        if (seenLootFilter)
                        {
                            error = new PolicyCompileError("Duplicate 'loot_filter' argument.", scope, arg.ValueOffset, arg.ValuePos.Line, arg.ValuePos.Column);
                            return false;
                        }
                        if (IsNoneLiteral(arg.Value))
                        {
                            action.LootFilter = null;
                        }
                        else if (!TryParseFlexibleEnum(UnquoteOptional(arg.Value), allowFlags: true, out EinheriLootFilter lf))
                        {
                            error = new PolicyCompileError($"Unknown loot_filter '{arg.Value}'.", scope, arg.ValueOffset, arg.ValuePos.Line, arg.ValuePos.Column);
                            return false;
                        }
                        else
                        {
                            action.LootFilter = lf;
                        }
                        seenLootFilter = true;
                        break;

                    case "affordance":
                    case "affordance_name":
                        if (seenAffordance)
                        {
                            error = new PolicyCompileError("Duplicate 'affordance' / 'affordance_name' argument.", scope, arg.ValueOffset, arg.ValuePos.Line, arg.ValuePos.Column);
                            return false;
                        }
                        if (!TryParseAffordance(arg.Value, ontology, out AffordanceHandle affHandle, out string? affErr))
                        {
                            error = new PolicyCompileError(affErr!, scope, arg.ValueOffset, arg.ValuePos.Line, arg.ValuePos.Column);
                            return false;
                        }
                        action.Affordance = affHandle;
                        seenAffordance = true;
                        break;

                    case "reason_code":
                    case "reason":
                        if (seenReasonCode)
                        {
                            error = new PolicyCompileError("Duplicate 'reason_code' argument.", scope, arg.ValueOffset, arg.ValuePos.Line, arg.ValuePos.Column);
                            return false;
                        }
                        if (!TryParseUintLiteral(arg.Value, out uint rc))
                        {
                            error = new PolicyCompileError($"Invalid reason_code '{arg.Value}'.", scope, arg.ValueOffset, arg.ValuePos.Line, arg.ValuePos.Column);
                            return false;
                        }
                        action.ReasonCode = rc;
                        seenReasonCode = true;
                        break;

                    case "move_axis":
                    case "aim_direction":
                    case "primary_fire":
                    case "secondary_fire":
                    case "action_mask":
                    case "has_aim_direction":
                    case "throttle":
                    case "steer":
                    case "strafe":
                    case "vertical":
                    case "fire":
                    case "boost":
                        if (kind != TacticalIntentKind.RawOverride)
                        {
                            error = new PolicyCompileError($"'{paramName}' is only valid on raw_override.", scope, arg.ValueOffset, arg.ValuePos.Line, arg.ValuePos.Column);
                            return false;
                        }
                        if (!rawBuilder.TryApply(paramName, arg.Value, out string? rawErr))
                        {
                            error = new PolicyCompileError(rawErr!, scope, arg.ValueOffset, arg.ValuePos.Line, arg.ValuePos.Column);
                            return false;
                        }
                        break;

                    default:
                        error = new PolicyCompileError($"Unknown argument '{paramName}' for action '{actionName}'.", scope, arg.KeyOffset, arg.KeyPos.Line, arg.KeyPos.Column);
                        return false;
                }
            }

            if (kind == TacticalIntentKind.RawOverride)
            {
                action.RawInput = rawBuilder.Build();
            }

            error = default;
            return true;
        }

        private struct RawOverrideBuilder
        {
            private uint _seen;
            private Vector3 _moveAxis;
            private float _throttle;
            private float _steer;
            private float _strafe;
            private float _vertical;
            private Vector3 _aim;
            private bool _hasAimVal;
            private float _primaryFire;
            private float _secondaryFire;
            private uint _actionMask;
            private bool _fireFlag;
            private bool _boostFlag;

            private const uint BitMoveAxis = 1u << 0;
            private const uint BitAimDir = 1u << 1;
            private const uint BitPrimaryFire = 1u << 2;
            private const uint BitSecondaryFire = 1u << 3;
            private const uint BitActionMask = 1u << 4;
            private const uint BitHasAim = 1u << 5;
            private const uint BitThrottle = 1u << 6;
            private const uint BitSteer = 1u << 7;
            private const uint BitStrafe = 1u << 8;
            private const uint BitVertical = 1u << 9;
            private const uint BitFire = 1u << 10;
            private const uint BitBoost = 1u << 11;
            private const uint ConvenienceAxisBits = BitThrottle | BitSteer | BitStrafe | BitVertical;

            public bool TryApply(string paramName, string rawValue, out string? error)
            {
                error = null;
                uint bit;
                switch (paramName)
                {
                    case "move_axis":
                        bit = BitMoveAxis;
                        if ((_seen & bit) != 0) { error = "Duplicate 'move_axis' argument."; return false; }
                        if ((_seen & ConvenienceAxisBits) != 0) { error = "raw_override cannot specify both 'move_axis' and convenience axis parameters."; return false; }
                        if (!TryParseVector3Literal(rawValue, out _moveAxis, out error)) return false;
                        break;
                    case "aim_direction":
                        bit = BitAimDir;
                        if ((_seen & bit) != 0) { error = "Duplicate 'aim_direction' argument."; return false; }
                        if (IsNoneLiteral(rawValue))
                        {
                            _aim = Vector3.Zero;
                            bit = 0u;
                            _seen |= BitAimDir;
                            return true;
                        }
                        if (!TryParseVector3Literal(rawValue, out _aim, out error)) return false;
                        break;
                    case "primary_fire":
                        bit = BitPrimaryFire;
                        if ((_seen & bit) != 0) { error = "Duplicate 'primary_fire' argument."; return false; }
                        if ((_seen & BitFire) != 0) { error = "raw_override cannot specify both 'primary_fire' and 'fire'."; return false; }
                        if (!TryParseFloatLiteral(rawValue, out _primaryFire)) { error = $"Invalid primary_fire '{rawValue}'."; return false; }
                        break;
                    case "secondary_fire":
                        bit = BitSecondaryFire;
                        if ((_seen & bit) != 0) { error = "Duplicate 'secondary_fire' argument."; return false; }
                        if (!TryParseFloatLiteral(rawValue, out _secondaryFire)) { error = $"Invalid secondary_fire '{rawValue}'."; return false; }
                        break;
                    case "action_mask":
                        bit = BitActionMask;
                        if ((_seen & bit) != 0) { error = "Duplicate 'action_mask' argument."; return false; }
                        if (!TryParseUintLiteral(rawValue, out _actionMask)) { error = $"Invalid action_mask '{rawValue}'."; return false; }
                        break;
                    case "has_aim_direction":
                        bit = BitHasAim;
                        if ((_seen & bit) != 0) { error = "Duplicate 'has_aim_direction' argument."; return false; }
                        if (!TryParseBoolLiteral(rawValue, out _hasAimVal)) { error = $"Invalid has_aim_direction '{rawValue}'."; return false; }
                        break;
                    case "throttle":
                        bit = BitThrottle;
                        if ((_seen & bit) != 0) { error = "Duplicate 'throttle' argument."; return false; }
                        if ((_seen & BitMoveAxis) != 0) { error = "raw_override cannot specify both 'move_axis' and 'throttle'."; return false; }
                        if (!TryParseFloatLiteral(rawValue, out _throttle)) { error = $"Invalid throttle '{rawValue}'."; return false; }
                        break;
                    case "steer":
                        bit = BitSteer;
                        if ((_seen & bit) != 0) { error = "Duplicate 'steer' argument."; return false; }
                        if ((_seen & BitMoveAxis) != 0) { error = "raw_override cannot specify both 'move_axis' and 'steer'."; return false; }
                        if (!TryParseFloatLiteral(rawValue, out _steer)) { error = $"Invalid steer '{rawValue}'."; return false; }
                        break;
                    case "strafe":
                        bit = BitStrafe;
                        if ((_seen & bit) != 0) { error = "Duplicate 'strafe' argument."; return false; }
                        if ((_seen & BitMoveAxis) != 0) { error = "raw_override cannot specify both 'move_axis' and 'strafe'."; return false; }
                        if (!TryParseFloatLiteral(rawValue, out _strafe)) { error = $"Invalid strafe '{rawValue}'."; return false; }
                        break;
                    case "vertical":
                        bit = BitVertical;
                        if ((_seen & bit) != 0) { error = "Duplicate 'vertical' argument."; return false; }
                        if ((_seen & BitMoveAxis) != 0) { error = "raw_override cannot specify both 'move_axis' and 'vertical'."; return false; }
                        if (!TryParseFloatLiteral(rawValue, out _vertical)) { error = $"Invalid vertical '{rawValue}'."; return false; }
                        break;
                    case "fire":
                        bit = BitFire;
                        if ((_seen & bit) != 0) { error = "Duplicate 'fire' argument."; return false; }
                        if ((_seen & BitPrimaryFire) != 0) { error = "raw_override cannot specify both 'primary_fire' and 'fire'."; return false; }
                        if (!TryParseBoolLiteral(rawValue, out _fireFlag)) { error = $"Invalid fire '{rawValue}'."; return false; }
                        break;
                    case "boost":
                        bit = BitBoost;
                        if ((_seen & bit) != 0) { error = "Duplicate 'boost' argument."; return false; }
                        if (!TryParseBoolLiteral(rawValue, out _boostFlag)) { error = $"Invalid boost '{rawValue}'."; return false; }
                        break;
                    default:
                        error = $"Unknown raw_override argument '{paramName}'.";
                        return false;
                }
                _seen |= bit;
                return true;
            }

            public EinheriRawInput Build()
            {
                Vector3 moveAxis = (_seen & BitMoveAxis) != 0
                    ? new Vector3(
                        Math.Clamp(_moveAxis.X, -1f, 1f),
                        Math.Clamp(_moveAxis.Y, -1f, 1f),
                        Math.Clamp(_moveAxis.Z, -1f, 1f))
                    : new Vector3(
                        Math.Clamp(_strafe + _steer, -1f, 1f),
                        Math.Clamp(_vertical, -1f, 1f),
                        Math.Clamp(_throttle, -1f, 1f));
                float primaryFire = (_seen & BitPrimaryFire) != 0 ? _primaryFire : (_fireFlag ? 1f : 0f);
                uint mask = _actionMask | (_boostFlag ? 1u : 0u);
                bool hasAim = (_seen & BitHasAim) != 0
                    ? _hasAimVal
                    : ((_seen & BitAimDir) != 0 && _aim.LengthSquared() > 1e-6f);
                return new EinheriRawInput(moveAxis, _aim, primaryFire, _secondaryFire, mask, hasAim);
            }
        }

        private static bool TryMapActionKind(string name, out TacticalIntentKind kind)
        {
            switch (name)
            {
                case "hold": kind = TacticalIntentKind.Hold; return true;
                case "move_to": kind = TacticalIntentKind.MoveTo; return true;
                case "engage_target": kind = TacticalIntentKind.EngageTarget; return true;
                case "attack_structure": kind = TacticalIntentKind.AttackStructure; return true;
                case "loot_nearest": kind = TacticalIntentKind.LootNearest; return true;
                case "retreat_and_repair": kind = TacticalIntentKind.RetreatAndRepair; return true;
                case "orbit_or_flank": kind = TacticalIntentKind.OrbitOrFlank; return true;
                case "interact_objective": kind = TacticalIntentKind.InteractObjective; return true;
                case "raw_override": kind = TacticalIntentKind.RawOverride; return true;
                default: kind = default; return false;
            }
        }

        private static bool TryGetPositionalParamName(TacticalIntentKind kind, int index, out string paramName)
        {
            paramName = string.Empty;
            switch (kind)
            {
                case TacticalIntentKind.Hold:
                    switch (index)
                    {
                        case 0: paramName = "look_at"; return true;
                        case 1: paramName = "fire_policy"; return true;
                        case 2: paramName = "reason_code"; return true;
                        default: return false;
                    }
                case TacticalIntentKind.MoveTo:
                    switch (index)
                    {
                        case 0: paramName = "destination"; return true;
                        case 1: paramName = "speed_scale"; return true;
                        case 2: paramName = "fire_policy"; return true;
                        case 3: paramName = "target"; return true;
                        case 4: paramName = "reason_code"; return true;
                        default: return false;
                    }
                case TacticalIntentKind.EngageTarget:
                    switch (index)
                    {
                        case 0: paramName = "target"; return true;
                        case 1: paramName = "desired_range"; return true;
                        case 2: paramName = "fire_policy"; return true;
                        case 3: paramName = "speed_scale"; return true;
                        case 4: paramName = "side_sign"; return true;
                        case 5: paramName = "reason_code"; return true;
                        default: return false;
                    }
                case TacticalIntentKind.AttackStructure:
                    switch (index)
                    {
                        case 0: paramName = "target"; return true;
                        case 1: paramName = "desired_range"; return true;
                        case 2: paramName = "fire_policy"; return true;
                        case 3: paramName = "speed_scale"; return true;
                        case 4: paramName = "reason_code"; return true;
                        default: return false;
                    }
                case TacticalIntentKind.LootNearest:
                    switch (index)
                    {
                        case 0: paramName = "loot_filter"; return true;
                        case 1: paramName = "target"; return true;
                        case 2: paramName = "fallback_position"; return true;
                        case 3: paramName = "speed_scale"; return true;
                        case 4: paramName = "fire_policy"; return true;
                        case 5: paramName = "reason_code"; return true;
                        default: return false;
                    }
                case TacticalIntentKind.RetreatAndRepair:
                    switch (index)
                    {
                        case 0: paramName = "safe_position"; return true;
                        case 1: paramName = "target"; return true;
                        case 2: paramName = "speed_scale"; return true;
                        case 3: paramName = "fire_policy"; return true;
                        case 4: paramName = "reason_code"; return true;
                        default: return false;
                    }
                case TacticalIntentKind.OrbitOrFlank:
                    switch (index)
                    {
                        case 0: paramName = "target"; return true;
                        case 1: paramName = "desired_range"; return true;
                        case 2: paramName = "fire_policy"; return true;
                        case 3: paramName = "speed_scale"; return true;
                        case 4: paramName = "side_sign"; return true;
                        case 5: paramName = "reason_code"; return true;
                        default: return false;
                    }
                case TacticalIntentKind.InteractObjective:
                    switch (index)
                    {
                        case 0: paramName = "target"; return true;
                        case 1: paramName = "affordance"; return true;
                        case 2: paramName = "desired_range"; return true;
                        case 3: paramName = "speed_scale"; return true;
                        case 4: paramName = "fire_policy"; return true;
                        case 5: paramName = "fallback_position"; return true;
                        case 6: paramName = "reason_code"; return true;
                        default: return false;
                    }
                case TacticalIntentKind.RawOverride:
                    switch (index)
                    {
                        case 0: paramName = "move_axis"; return true;
                        case 1: paramName = "aim_direction"; return true;
                        case 2: paramName = "primary_fire"; return true;
                        case 3: paramName = "secondary_fire"; return true;
                        case 4: paramName = "action_mask"; return true;
                        case 5: paramName = "has_aim_direction"; return true;
                        case 6: paramName = "reason_code"; return true;
                        default: return false;
                    }
                default:
                    return false;
            }
        }

        private static bool TryParseTargetBinding(string raw, out PolicyTargetBinding binding, out string? error)
        {
            error = null;
            string t = raw.Trim();
            if (IsNoneLiteral(t))
            {
                binding = PolicyTargetBinding.None;
                return true;
            }

            if (TryParseUlongLiteral(t, out ulong directHandle))
            {
                binding = PolicyTargetBinding.Handle(directHandle);
                return true;
            }

            if (t.StartsWith("handle", StringComparison.Ordinal))
            {
                int idx = "handle".Length;
                while (idx < t.Length && t[idx] == ' ')
                {
                    idx++;
                }
                if (idx < t.Length && t[idx] == '(' && t[t.Length - 1] == ')')
                {
                    string inner = t.Substring(idx + 1, t.Length - idx - 2).Trim();
                    if (TryParseUlongLiteral(inner, out ulong h))
                    {
                        binding = PolicyTargetBinding.Handle(h);
                        return true;
                    }
                    error = $"Invalid handle(...) value '{inner}'.";
                    binding = PolicyTargetBinding.None;
                    return false;
                }
            }

            string slotName = UnquoteOptional(t).Trim().ToLowerInvariant();
            switch (slotName)
            {
                case "none": binding = PolicyTargetBinding.None; return true;
                case "best_hostile": binding = PolicyTargetBinding.BestHostile; return true;
                case "nearest_hostile": binding = PolicyTargetBinding.NearestHostile; return true;
                case "nearest_structure": binding = PolicyTargetBinding.NearestStructure; return true;
                case "nearest_loot": binding = PolicyTargetBinding.NearestLoot; return true;
                case "nearest_repair": binding = PolicyTargetBinding.NearestRepair; return true;
                case "nearest_objective": binding = PolicyTargetBinding.NearestObjective; return true;
                case "nearest_ordnance": binding = PolicyTargetBinding.NearestOrdnance; return true;
                case "nearest_ally": binding = PolicyTargetBinding.NearestAlly; return true;
                case "pinned_target": binding = PolicyTargetBinding.PinnedTarget; return true;
                default:
                    binding = PolicyTargetBinding.None;
                    error = $"Unknown policy action target '{t}'.";
                    return false;
            }
        }

        private static bool TryParseAffordance(
            string raw,
            SmartObjectOntology? ontology,
            out AffordanceHandle handle,
            out string? error)
        {
            error = null;
            handle = default;
            string t = raw.Trim();
            if (IsNoneLiteral(t))
            {
                return true;
            }

            if (TryParseUlongLiteral(t, out ulong packed))
            {
                if (packed == 0UL)
                {
                    return true;
                }
                uint ontId = (uint)(packed >> 32);
                ushort archId = (ushort)((packed >> 16) & 0xFFFFUL);
                ushort affIdx = (ushort)(packed & 0xFFFFUL);
                handle = new AffordanceHandle(ontId, archId, affIdx);
                return true;
            }

            string wireName = UnquoteOptional(t).Trim();
            if (string.IsNullOrWhiteSpace(wireName))
            {
                return true;
            }

            if (ontology != null && ontology.TryResolveAffordanceWireName(wireName, out AffordanceHandle resolved))
            {
                handle = resolved;
                return true;
            }

            error = $"Unresolved affordance_name '{wireName}'.";
            return false;
        }

        private static bool TryParseVector3Literal(string raw, out Vector3 vec, out string? error)
        {
            error = null;
            vec = Vector3.Zero;
            string t = raw.Trim();

            if (t.StartsWith("vec3", StringComparison.Ordinal))
            {
                int k = "vec3".Length;
                while (k < t.Length && t[k] == ' ')
                {
                    k++;
                }
                t = t.Substring(k);
            }

            if (t.Length < 2 || !((t[0] == '(' && t[t.Length - 1] == ')') || (t[0] == '[' && t[t.Length - 1] == ']')))
            {
                error = $"Expected vector literal '(x, y, z)' or '[x, y, z]', got '{raw}'.";
                return false;
            }

            string inner = t.Substring(1, t.Length - 2).Trim();
            if (string.IsNullOrEmpty(inner))
            {
                error = "Vector literal cannot be empty.";
                return false;
            }

            string[] parts = inner.Split(',');
            if (parts.Length < 2 || parts.Length > 3)
            {
                error = $"Vector literal expects 2 or 3 components, got {parts.Length}.";
                return false;
            }

            var coords = new float[parts.Length];
            for (int i = 0; i < parts.Length; i++)
            {
                if (!TryParseFloatLiteral(parts[i], out coords[i]))
                {
                    error = $"Invalid float component '{parts[i].Trim()}' in vector literal.";
                    return false;
                }
            }

            vec = coords.Length == 2
                ? new Vector3(coords[0], 0f, coords[1])
                : new Vector3(coords[0], coords[1], coords[2]);
            return true;
        }

        private static bool TryParseFlexibleEnum<TEnum>(string raw, bool allowFlags, out TEnum value)
            where TEnum : struct, Enum
        {
            string trimmed = raw.Trim();
            if (trimmed.IndexOf(',') < 0 && trimmed.IndexOf('|') < 0)
            {
                if (Enum.TryParse(trimmed, ignoreCase: true, out value) && Enum.IsDefined(typeof(TEnum), value))
                {
                    return true;
                }
                value = default;

                string normalized = NormalizeEnumIdent(trimmed);
                foreach (string name in Enum.GetNames(typeof(TEnum)))
                {
                    if (string.Equals(NormalizeEnumIdent(name), normalized, StringComparison.OrdinalIgnoreCase))
                    {
                        value = (TEnum)Enum.Parse(typeof(TEnum), name);
                        return true;
                    }
                }
            }

            if (allowFlags && (trimmed.IndexOf('|') >= 0 || trimmed.IndexOf(',') >= 0))
            {
                char sep = trimmed.IndexOf('|') >= 0 ? '|' : ',';
                string[] parts = trimmed.Split(sep);
                ulong combined = 0;
                for (int i = 0; i < parts.Length; i++)
                {
                    if (!TryParseFlexibleEnum(parts[i], allowFlags: false, out TEnum part))
                    {
                        value = default;
                        return false;
                    }
                    combined |= Convert.ToUInt64(part, CultureInfo.InvariantCulture);
                }
                value = (TEnum)Enum.ToObject(typeof(TEnum), combined);
                return true;
            }

            value = default;
            return false;
        }

        private static string NormalizeEnumIdent(string s)
        {
            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c != '_' && c != '-' && c != ' ')
                {
                    sb.Append(char.ToLowerInvariant(c));
                }
            }
            return sb.ToString();
        }

        private static string UnquoteOptional(string s)
        {
            string t = s.Trim();
            if (t.Length >= 2 && ((t[0] == '"' && t[t.Length - 1] == '"') || (t[0] == '\'' && t[t.Length - 1] == '\'')))
            {
                int i = 0;
                if (TryReadStringLiteral(t, ref i, out string unquoted, out _, out _) && i == t.Length)
                {
                    return unquoted;
                }
            }
            return t;
        }

        private static bool IsNoneLiteral(string raw)
        {
            string t = raw.Trim();
            return string.Equals(t, "None", StringComparison.Ordinal) || string.Equals(t, "null", StringComparison.Ordinal);
        }

        private static bool TryParseBoolLiteral(string raw, out bool val)
        {
            string t = raw.Trim();
            if (string.Equals(t, "True", StringComparison.Ordinal) || string.Equals(t, "true", StringComparison.Ordinal))
            {
                val = true;
                return true;
            }
            if (string.Equals(t, "False", StringComparison.Ordinal) || string.Equals(t, "false", StringComparison.Ordinal))
            {
                val = false;
                return true;
            }
            val = false;
            return false;
        }

        private static bool TryParseFloatLiteral(string raw, out float val)
        {
            string t = raw.Trim();
            if (float.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out val) && float.IsFinite(val))
            {
                return true;
            }
            val = 0f;
            return false;
        }

        private static bool TryParseUintLiteral(string raw, out uint val)
        {
            string t = raw.Trim();
            if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                return uint.TryParse(t.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out val);
            }
            return uint.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out val);
        }

        private static bool TryParseUlongLiteral(string raw, out ulong val)
        {
            string t = raw.Trim();
            if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                return ulong.TryParse(t.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out val);
            }
            return ulong.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out val);
        }

        private readonly struct ArgSlice
        {
            public readonly string? Key;
            public readonly int KeyOffset;
            public readonly SourcePos KeyPos;
            public readonly string Value;
            public readonly int ValueOffset;
            public readonly SourcePos ValuePos;

            public ArgSlice(
                string? key,
                int keyOffset,
                SourcePos keyPos,
                string value,
                int valueOffset,
                SourcePos valuePos)
            {
                Key = key;
                KeyOffset = keyOffset;
                KeyPos = keyPos;
                Value = value;
                ValueOffset = valueOffset;
                ValuePos = valuePos;
            }
        }

        private static bool SplitTopLevelArgs(
            string slice,
            int sliceBaseOffset,
            LogicalLine line,
            string scope,
            out List<ArgSlice> result,
            out PolicyCompileError error)
        {
            result = new List<ArgSlice>();
            int paren = 0;
            int bracket = 0;
            bool inStr = false;
            char quote = '\0';
            int start = 0;

            for (int i = 0; i <= slice.Length; i++)
            {
                if (i == slice.Length || (!inStr && paren == 0 && bracket == 0 && slice[i] == ','))
                {
                    int segLen = i - start;
                    string seg = slice.Substring(start, segLen);
                    string trimmed = seg.Trim();
                    if (string.IsNullOrEmpty(trimmed))
                    {
                        // Allow trailing comma at the end of argument list (Python style)
                        if (i == slice.Length && result.Count > 0)
                        {
                            break;
                        }
                        int errOff = sliceBaseOffset + start;
                        SourcePos p = line.PosAt(errOff);
                        error = new PolicyCompileError("Empty argument in argument list.", scope, errOff, p.Line, p.Column);
                        return false;
                    }

                    int leadWs = seg.Length - seg.TrimStart().Length;
                    int segBaseOff = sliceBaseOffset + start + leadWs;
                    if (TryFindAssignmentEquals(trimmed, out int eqIdx))
                    {
                        string key = trimmed.Substring(0, eqIdx).Trim();
                        string val = trimmed.Substring(eqIdx + 1).Trim();
                        int valLead = trimmed.Substring(eqIdx + 1).Length - trimmed.Substring(eqIdx + 1).TrimStart().Length;
                        int valOff = segBaseOff + eqIdx + 1 + valLead;
                        result.Add(new ArgSlice(
                            key,
                            segBaseOff,
                            line.PosAt(segBaseOff),
                            val,
                            valOff,
                            line.PosAt(valOff)));
                    }
                    else
                    {
                        result.Add(new ArgSlice(
                            null,
                            segBaseOff,
                            line.PosAt(segBaseOff),
                            trimmed,
                            segBaseOff,
                            line.PosAt(segBaseOff)));
                    }

                    start = i + 1;
                    continue;
                }

                char c = slice[i];
                if (inStr)
                {
                    if (c == '\\')
                    {
                        i++;
                        continue;
                    }
                    if (c == quote)
                    {
                        inStr = false;
                    }
                    continue;
                }

                if (c == '\'' || c == '"')
                {
                    inStr = true;
                    quote = c;
                }
                else if (c == '(') paren++;
                else if (c == ')' && paren > 0) paren--;
                else if (c == '[') bracket++;
                else if (c == ']' && bracket > 0) bracket--;
            }

            error = default;
            return true;
        }

        private static bool TryFindAssignmentEquals(string text, out int eqIndex)
        {
            int paren = 0;
            int bracket = 0;
            bool inStr = false;
            char quote = '\0';

            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (inStr)
                {
                    if (c == '\\')
                    {
                        i++;
                        continue;
                    }
                    if (c == quote)
                    {
                        inStr = false;
                    }
                    continue;
                }

                if (c == '\'' || c == '"')
                {
                    inStr = true;
                    quote = c;
                    continue;
                }
                if (c == '(') { paren++; continue; }
                if (c == ')' && paren > 0) { paren--; continue; }
                if (c == '[') { bracket++; continue; }
                if (c == ']' && bracket > 0) { bracket--; continue; }

                if (paren == 0 && bracket == 0 && c == '=')
                {
                    char prev = i > 0 ? text[i - 1] : '\0';
                    char next = i + 1 < text.Length ? text[i + 1] : '\0';
                    if (prev != '!' && prev != '<' && prev != '>' && prev != '=' && next != '=')
                    {
                        eqIndex = i;
                        return true;
                    }
                }
            }

            eqIndex = -1;
            return false;
        }

        private static int FindTrailingColon(string text)
        {
            int paren = 0;
            int bracket = 0;
            bool inStr = false;
            char quote = '\0';

            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (inStr)
                {
                    if (c == '\\')
                    {
                        i++;
                        continue;
                    }
                    if (c == quote)
                    {
                        inStr = false;
                    }
                    continue;
                }

                if (c == '\'' || c == '"')
                {
                    inStr = true;
                    quote = c;
                }
                else if (c == '(') paren++;
                else if (c == ')' && paren > 0) paren--;
                else if (c == '[') bracket++;
                else if (c == ']' && bracket > 0) bracket--;
                else if (c == ':' && paren == 0 && bracket == 0)
                {
                    // Make sure nothing remains after ':' (trailing whitespace already stripped)
                    bool onlySpaceAfter = true;
                    for (int j = i + 1; j < text.Length; j++)
                    {
                        if (text[j] != ' ')
                        {
                            onlySpaceAfter = false;
                            break;
                        }
                    }
                    if (onlySpaceAfter)
                    {
                        return i;
                    }
                }
            }

            return -1;
        }

        private static int FindMatchingClose(string text, int openIndex, char openChar, char closeChar)
        {
            int depth = 0;
            bool inStr = false;
            char quote = '\0';
            for (int i = openIndex; i < text.Length; i++)
            {
                char c = text[i];
                if (inStr)
                {
                    if (c == '\\')
                    {
                        i++;
                        continue;
                    }
                    if (c == quote)
                    {
                        inStr = false;
                    }
                    continue;
                }
                if (c == '\'' || c == '"')
                {
                    inStr = true;
                    quote = c;
                }
                else if (c == openChar) depth++;
                else if (c == closeChar)
                {
                    depth--;
                    if (depth == 0)
                    {
                        return i;
                    }
                }
            }
            return -1;
        }

        private static bool TryReadStringLiteral(
            string text,
            ref int idx,
            out string value,
            out int errorOffset,
            out string errorMessage)
        {
            char quote = text[idx];
            int start = idx;
            idx++;
            var sb = new StringBuilder();
            while (idx < text.Length)
            {
                char c = text[idx];
                if (c == '\\')
                {
                    idx++;
                    if (idx >= text.Length)
                    {
                        break;
                    }
                    sb.Append(text[idx]);
                    idx++;
                    continue;
                }
                if (c == quote)
                {
                    idx++;
                    value = sb.ToString();
                    errorOffset = 0;
                    errorMessage = string.Empty;
                    return true;
                }
                sb.Append(c);
                idx++;
            }

            value = string.Empty;
            errorOffset = start;
            errorMessage = "Unterminated string literal.";
            return false;
        }

        private static string TrimForError(string text)
            => text.Length <= 40 ? text : text.Substring(0, 40) + "...";

        // =====================================================================
        // Token-aware Pythonic expression lowering (never regex)
        // =====================================================================

        private enum ExprTokKind : byte
        {
            Eof = 0,
            Number = 1,
            Ident = 2,
            String = 3,
            LParen = 4,
            RParen = 5,
            Comma = 6,
            Dot = 7,
            Question = 8,
            Colon = 9,
            Plus = 10,
            Minus = 11,
            Star = 12,
            Slash = 13,
            Percent = 14,
            Bang = 15,
            Lt = 16,
            Le = 17,
            Gt = 18,
            Ge = 19,
            Eq = 20,
            Ne = 21,
            And = 22,
            Or = 23,
            KwNot = 24,
            KwAnd = 25,
            KwOr = 26,
            KwIf = 27,
            KwElse = 28
        }

        private readonly struct ExprTok
        {
            public readonly ExprTokKind Kind;
            public readonly int Start;
            public readonly int Length;
            public readonly string Raw;

            public ExprTok(ExprTokKind kind, int start, int length, string raw)
            {
                Kind = kind;
                Start = start;
                Length = length;
                Raw = raw;
            }
        }

        private readonly struct LoweredNode
        {
            public readonly string Text;
            public readonly SourcePos[] Positions;
            public readonly bool IsCompound;

            public LoweredNode(string text, SourcePos[] positions, bool isCompound)
            {
                Text = text;
                Positions = positions;
                IsCompound = isCompound;
            }
        }

        private static bool TryLowerExpression(
            LogicalLine line,
            int baseOffset,
            string exprText,
            string scope,
            Dictionary<string, SourcePos[]> exprPosMaps,
            out string lowered,
            out PolicyCompileError error)
        {
            lowered = string.Empty;
            if (string.IsNullOrWhiteSpace(exprText))
            {
                SourcePos p = line.PosAt(baseOffset);
                error = new PolicyCompileError("Expression cannot be empty.", scope, 0, p.Line, p.Column);
                return false;
            }

            if (!TokenizeExpression(line, baseOffset, exprText, scope, out List<ExprTok> tokens, out error))
            {
                return false;
            }

            var parser = new ExprLowerParser(line, baseOffset, tokens, scope);
            if (!parser.LowerAll(out lowered, out SourcePos[] posMap, out error))
            {
                return false;
            }

            exprPosMaps[scope] = posMap;
            return true;
        }

        private static bool TokenizeExpression(
            LogicalLine line,
            int baseOffset,
            string text,
            string scope,
            out List<ExprTok> tokens,
            out PolicyCompileError error)
        {
            tokens = new List<ExprTok>(16);
            int i = 0;
            int n = text.Length;

            while (i < n)
            {
                char c = text[i];
                if (char.IsWhiteSpace(c))
                {
                    i++;
                    continue;
                }

                // Number literal
                if ((c >= '0' && c <= '9') || (c == '.' && i + 1 < n && text[i + 1] >= '0' && text[i + 1] <= '9'))
                {
                    int start = i;
                    bool sawDot = false;
                    if (c == '.')
                    {
                        sawDot = true;
                        i++;
                    }
                    while (i < n && text[i] >= '0' && text[i] <= '9') i++;
                    if (!sawDot && i < n && text[i] == '.')
                    {
                        i++;
                        while (i < n && text[i] >= '0' && text[i] <= '9') i++;
                    }
                    if (i < n && (text[i] == 'e' || text[i] == 'E'))
                    {
                        i++;
                        if (i < n && (text[i] == '+' || text[i] == '-')) i++;
                        if (i >= n || text[i] < '0' || text[i] > '9')
                        {
                            SourcePos ep = line.PosAt(baseOffset + start);
                            error = new PolicyCompileError("Malformed numeric exponent.", scope, start, ep.Line, ep.Column);
                            return false;
                        }
                        while (i < n && text[i] >= '0' && text[i] <= '9') i++;
                    }
                    if (i < n && ((text[i] >= 'a' && text[i] <= 'z') || (text[i] >= 'A' && text[i] <= 'Z') || text[i] == '_'))
                    {
                        SourcePos sp = line.PosAt(baseOffset + start);
                        error = new PolicyCompileError("Invalid numeric literal suffix.", scope, start, sp.Line, sp.Column);
                        return false;
                    }
                    int len = i - start;
                    tokens.Add(new ExprTok(ExprTokKind.Number, start, len, text.Substring(start, len)));
                    continue;
                }

                // Identifier or Pythonic keyword
                if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c == '_')
                {
                    int start = i;
                    i++;
                    while (i < n && IsIdentChar(text[i])) i++;
                    int len = i - start;
                    string ident = text.Substring(start, len);
                    ExprTokKind kind;
                    string raw = ident;
                    switch (ident)
                    {
                        case "and": kind = ExprTokKind.KwAnd; break;
                        case "or": kind = ExprTokKind.KwOr; break;
                        case "not": kind = ExprTokKind.KwNot; break;
                        case "if": kind = ExprTokKind.KwIf; break;
                        case "else": kind = ExprTokKind.KwElse; break;
                        case "True": kind = ExprTokKind.Ident; raw = "true"; break;
                        case "False": kind = ExprTokKind.Ident; raw = "false"; break;
                        default: kind = ExprTokKind.Ident; break;
                    }
                    tokens.Add(new ExprTok(kind, start, len, raw));
                    continue;
                }

                // String literal (preserved verbatim!)
                if (c == '\'' || c == '"')
                {
                    char quote = c;
                    int start = i;
                    i++;
                    bool closed = false;
                    while (i < n)
                    {
                        char sc = text[i];
                        if (sc == '\\')
                        {
                            i += 2;
                            continue;
                        }
                        if (sc == quote)
                        {
                            closed = true;
                            i++;
                            break;
                        }
                        i++;
                    }
                    if (!closed)
                    {
                        SourcePos sp = line.PosAt(baseOffset + start);
                        error = new PolicyCompileError("Unterminated string literal.", scope, start, sp.Line, sp.Column);
                        return false;
                    }
                    int len = i - start;
                    tokens.Add(new ExprTok(ExprTokKind.String, start, len, text.Substring(start, len)));
                    continue;
                }

                // Two-character operators
                if (i + 1 < n)
                {
                    char next = text[i + 1];
                    if (c == '<' && next == '=') { tokens.Add(new ExprTok(ExprTokKind.Le, i, 2, "<=")); i += 2; continue; }
                    if (c == '>' && next == '=') { tokens.Add(new ExprTok(ExprTokKind.Ge, i, 2, ">=")); i += 2; continue; }
                    if (c == '=' && next == '=') { tokens.Add(new ExprTok(ExprTokKind.Eq, i, 2, "==")); i += 2; continue; }
                    if (c == '!' && next == '=') { tokens.Add(new ExprTok(ExprTokKind.Ne, i, 2, "!=")); i += 2; continue; }
                    if (c == '&' && next == '&') { tokens.Add(new ExprTok(ExprTokKind.And, i, 2, "&&")); i += 2; continue; }
                    if (c == '|' && next == '|') { tokens.Add(new ExprTok(ExprTokKind.Or, i, 2, "||")); i += 2; continue; }
                }

                switch (c)
                {
                    case '(': tokens.Add(new ExprTok(ExprTokKind.LParen, i, 1, "(")); i++; break;
                    case ')': tokens.Add(new ExprTok(ExprTokKind.RParen, i, 1, ")")); i++; break;
                    case ',': tokens.Add(new ExprTok(ExprTokKind.Comma, i, 1, ",")); i++; break;
                    case '.': tokens.Add(new ExprTok(ExprTokKind.Dot, i, 1, ".")); i++; break;
                    case '?': tokens.Add(new ExprTok(ExprTokKind.Question, i, 1, "?")); i++; break;
                    case ':': tokens.Add(new ExprTok(ExprTokKind.Colon, i, 1, ":")); i++; break;
                    case '+': tokens.Add(new ExprTok(ExprTokKind.Plus, i, 1, "+")); i++; break;
                    case '-': tokens.Add(new ExprTok(ExprTokKind.Minus, i, 1, "-")); i++; break;
                    case '*': tokens.Add(new ExprTok(ExprTokKind.Star, i, 1, "*")); i++; break;
                    case '/': tokens.Add(new ExprTok(ExprTokKind.Slash, i, 1, "/")); i++; break;
                    case '%': tokens.Add(new ExprTok(ExprTokKind.Percent, i, 1, "%")); i++; break;
                    case '!': tokens.Add(new ExprTok(ExprTokKind.Bang, i, 1, "!")); i++; break;
                    case '<': tokens.Add(new ExprTok(ExprTokKind.Lt, i, 1, "<")); i++; break;
                    case '>': tokens.Add(new ExprTok(ExprTokKind.Gt, i, 1, ">")); i++; break;
                    default:
                    {
                        SourcePos up = line.PosAt(baseOffset + i);
                        error = new PolicyCompileError($"Unexpected character '{c}'.", scope, i, up.Line, up.Column);
                        return false;
                    }
                }
            }

            tokens.Add(new ExprTok(ExprTokKind.Eof, n, 0, string.Empty));
            error = default;
            return true;
        }

        private sealed class ExprLowerParser
        {
            private const int MaxDepth = 64;
            private readonly LogicalLine _line;
            private readonly int _baseOffset;
            private readonly List<ExprTok> _tokens;
            private readonly string _scope;
            private int _pos;
            private int _depth;
            private PolicyCompileError _error;

            public ExprLowerParser(LogicalLine line, int baseOffset, List<ExprTok> tokens, string scope)
            {
                _line = line;
                _baseOffset = baseOffset;
                _tokens = tokens;
                _scope = scope;
            }

            private ExprTok Current => _tokens[_pos];

            public bool LowerAll(out string lowered, out SourcePos[] posMap, out PolicyCompileError error)
            {
                if (!ParseConditional(out LoweredNode root))
                {
                    lowered = string.Empty;
                    posMap = Array.Empty<SourcePos>();
                    error = _error;
                    return false;
                }

                if (Current.Kind != ExprTokKind.Eof)
                {
                    SourcePos p = _line.PosAt(_baseOffset + Current.Start);
                    lowered = string.Empty;
                    posMap = Array.Empty<SourcePos>();
                    error = new PolicyCompileError(
                        $"Unexpected token '{Current.Raw}' in expression.",
                        _scope,
                        Current.Start,
                        p.Line,
                        p.Column);
                    return false;
                }

                lowered = root.Text;
                posMap = root.Positions;
                error = default;
                return true;
            }

            private SourcePos PosOf(ExprTok tok) => _line.PosAt(_baseOffset + tok.Start);

            private LoweredNode NodeFromToken(ExprTok tok)
            {
                var positions = new SourcePos[tok.Raw.Length];
                if (tok.Raw.Length == tok.Length)
                {
                    for (int k = 0; k < tok.Raw.Length; k++)
                    {
                        positions[k] = _line.PosAt(_baseOffset + tok.Start + k);
                    }
                }
                else
                {
                    SourcePos p = PosOf(tok);
                    for (int k = 0; k < tok.Raw.Length; k++)
                    {
                        positions[k] = p;
                    }
                }
                return new LoweredNode(tok.Raw, positions, isCompound: false);
            }

            private static LoweredNode Combine(
                bool isCompound,
                params (string? Literal, SourcePos Anchor, LoweredNode? Node)[] parts)
            {
                int totalLen = 0;
                for (int i = 0; i < parts.Length; i++)
                {
                    if (parts[i].Node.HasValue) totalLen += parts[i].Node!.Value.Text.Length;
                    else if (parts[i].Literal != null) totalLen += parts[i].Literal!.Length;
                }

                var sb = new StringBuilder(totalLen);
                var positions = new SourcePos[totalLen];
                int cursor = 0;
                for (int i = 0; i < parts.Length; i++)
                {
                    if (parts[i].Node.HasValue)
                    {
                        LoweredNode n = parts[i].Node!.Value;
                        sb.Append(n.Text);
                        Array.Copy(n.Positions, 0, positions, cursor, n.Positions.Length);
                        cursor += n.Positions.Length;
                    }
                    else if (parts[i].Literal != null)
                    {
                        string lit = parts[i].Literal!;
                        SourcePos anc = parts[i].Anchor;
                        sb.Append(lit);
                        for (int k = 0; k < lit.Length; k++)
                        {
                            positions[cursor++] = anc;
                        }
                    }
                }
                return new LoweredNode(sb.ToString(), positions, isCompound);
            }

            private bool Fail(string msg, int offset)
            {
                if (!_error.HasError)
                {
                    SourcePos p = _line.PosAt(_baseOffset + offset);
                    _error = new PolicyCompileError(msg, _scope, offset, p.Line, p.Column);
                }
                return false;
            }

            private bool EnterDepth(int offset)
            {
                _depth++;
                if (_depth > MaxDepth)
                {
                    return Fail($"Expression nesting exceeds {MaxDepth}.", offset);
                }
                return true;
            }

            private void ExitDepth() => _depth--;

            private bool ParseConditional(out LoweredNode node)
            {
                node = default;
                if (!EnterDepth(Current.Start)) return false;
                try
                {
                    if (!ParseOr(out LoweredNode first)) return false;

                    if (Current.Kind == ExprTokKind.Question)
                    {
                        ExprTok qTok = Current;
                        _pos++;
                        if (!ParseConditional(out LoweredNode trueExpr)) return false;
                        if (Current.Kind != ExprTokKind.Colon)
                        {
                            return Fail("Expected ':' in ternary conditional expression.", Current.Start);
                        }
                        ExprTok cTok = Current;
                        _pos++;
                        if (!ParseConditional(out LoweredNode falseExpr)) return false;
                        node = Combine(true,
                            (null, default, first),
                            (" ? ", PosOf(qTok), null),
                            (null, default, trueExpr),
                            (" : ", PosOf(cTok), null),
                            (null, default, falseExpr));
                        return true;
                    }

                    if (Current.Kind == ExprTokKind.KwIf)
                    {
                        ExprTok ifTok = Current;
                        _pos++;
                        if (!ParseOr(out LoweredNode condExpr)) return false;
                        if (Current.Kind != ExprTokKind.KwElse)
                        {
                            return Fail("Expected 'else' in conditional expression 'a if cond else b'.", Current.Start);
                        }
                        ExprTok elseTok = Current;
                        _pos++;
                        if (!ParseConditional(out LoweredNode falseExpr)) return false;
                        node = Combine(true,
                            (null, default, condExpr),
                            (" ? ", PosOf(ifTok), null),
                            (null, default, first),
                            (" : ", PosOf(elseTok), null),
                            (null, default, falseExpr));
                        return true;
                    }

                    node = first;
                    return true;
                }
                finally
                {
                    ExitDepth();
                }
            }

            private bool ParseOr(out LoweredNode node)
            {
                node = default;
                if (!ParseAnd(out node)) return false;

                while (Current.Kind == ExprTokKind.Or || Current.Kind == ExprTokKind.KwOr)
                {
                    ExprTok opTok = Current;
                    _pos++;
                    if (!ParseAnd(out LoweredNode rhs)) return false;
                    node = Combine(true,
                        (null, default, node),
                        (" || ", PosOf(opTok), null),
                        (null, default, rhs));
                }
                return true;
            }

            private bool ParseAnd(out LoweredNode node)
            {
                node = default;
                if (!ParseNot(out node)) return false;

                while (Current.Kind == ExprTokKind.And || Current.Kind == ExprTokKind.KwAnd)
                {
                    ExprTok opTok = Current;
                    _pos++;
                    if (!ParseNot(out LoweredNode rhs)) return false;
                    node = Combine(true,
                        (null, default, node),
                        (" && ", PosOf(opTok), null),
                        (null, default, rhs));
                }
                return true;
            }

            private bool ParseNot(out LoweredNode node)
            {
                node = default;
                if (Current.Kind == ExprTokKind.KwNot)
                {
                    if (!EnterDepth(Current.Start)) return false;
                    try
                    {
                        ExprTok notTok = Current;
                        SourcePos np = PosOf(notTok);
                        _pos++;
                        if (!ParseNot(out LoweredNode inner)) return false;
                        node = inner.IsCompound
                            ? Combine(false, ("!(", np, null), (null, default, inner), (")", np, null))
                            : Combine(false, ("!", np, null), (null, default, inner));
                        return true;
                    }
                    finally
                    {
                        ExitDepth();
                    }
                }
                return ParseEquality(out node);
            }

            private bool ParseEquality(out LoweredNode node)
            {
                node = default;
                if (!ParseRelational(out node)) return false;

                while (Current.Kind == ExprTokKind.Eq || Current.Kind == ExprTokKind.Ne)
                {
                    ExprTok opTok = Current;
                    _pos++;
                    if (!ParseRelational(out LoweredNode rhs)) return false;
                    node = Combine(true,
                        (null, default, node),
                        (" " + opTok.Raw + " ", PosOf(opTok), null),
                        (null, default, rhs));
                }
                return true;
            }

            private bool ParseRelational(out LoweredNode node)
            {
                node = default;
                if (!ParseAdditive(out node)) return false;

                while (Current.Kind == ExprTokKind.Lt || Current.Kind == ExprTokKind.Le ||
                       Current.Kind == ExprTokKind.Gt || Current.Kind == ExprTokKind.Ge)
                {
                    ExprTok opTok = Current;
                    _pos++;
                    if (!ParseAdditive(out LoweredNode rhs)) return false;
                    node = Combine(true,
                        (null, default, node),
                        (" " + opTok.Raw + " ", PosOf(opTok), null),
                        (null, default, rhs));
                }
                return true;
            }

            private bool ParseAdditive(out LoweredNode node)
            {
                node = default;
                if (!ParseMultiplicative(out node)) return false;

                while (Current.Kind == ExprTokKind.Plus || Current.Kind == ExprTokKind.Minus)
                {
                    ExprTok opTok = Current;
                    _pos++;
                    if (!ParseMultiplicative(out LoweredNode rhs)) return false;
                    node = Combine(true,
                        (null, default, node),
                        (" " + opTok.Raw + " ", PosOf(opTok), null),
                        (null, default, rhs));
                }
                return true;
            }

            private bool ParseMultiplicative(out LoweredNode node)
            {
                node = default;
                if (!ParseUnary(out node)) return false;

                while (Current.Kind == ExprTokKind.Star || Current.Kind == ExprTokKind.Slash || Current.Kind == ExprTokKind.Percent)
                {
                    ExprTok opTok = Current;
                    _pos++;
                    if (!ParseUnary(out LoweredNode rhs)) return false;
                    node = Combine(true,
                        (null, default, node),
                        (" " + opTok.Raw + " ", PosOf(opTok), null),
                        (null, default, rhs));
                }
                return true;
            }

            private bool ParseUnary(out LoweredNode node)
            {
                node = default;
                if (!EnterDepth(Current.Start)) return false;
                try
                {
                    if (Current.Kind == ExprTokKind.Plus || Current.Kind == ExprTokKind.Minus || Current.Kind == ExprTokKind.Bang)
                    {
                        ExprTok opTok = Current;
                        SourcePos opPos = PosOf(opTok);
                        _pos++;
                        if (!ParseUnary(out LoweredNode rhs)) return false;
                        node = rhs.IsCompound
                            ? Combine(false, (opTok.Raw + "(", opPos, null), (null, default, rhs), (")", opPos, null))
                            : Combine(false, (opTok.Raw, opPos, null), (null, default, rhs));
                        return true;
                    }
                    return ParsePrimary(out node);
                }
                finally
                {
                    ExitDepth();
                }
            }

            private bool ParsePrimary(out LoweredNode node)
            {
                node = default;
                ExprTok tok = Current;
                switch (tok.Kind)
                {
                    case ExprTokKind.Number:
                    case ExprTokKind.String:
                        _pos++;
                        node = NodeFromToken(tok);
                        return true;

                    case ExprTokKind.LParen:
                    {
                        ExprTok lp = Current;
                        _pos++;
                        if (!ParseConditional(out LoweredNode inner)) return false;
                        if (Current.Kind != ExprTokKind.RParen)
                        {
                            return Fail("Expected closing ')'.", Current.Start);
                        }
                        ExprTok rp = Current;
                        _pos++;
                        node = Combine(false, ("(", PosOf(lp), null), (null, default, inner), (")", PosOf(rp), null));
                        return true;
                    }

                    case ExprTokKind.Ident:
                        _pos++;
                        LoweredNode identNode = NodeFromToken(tok);
                        if (Current.Kind == ExprTokKind.LParen)
                        {
                            ExprTok lp = Current;
                            _pos++;
                            var parts = new List<(string? Literal, SourcePos Anchor, LoweredNode? Node)>
                            {
                                (null, default, identNode),
                                ("(", PosOf(lp), null)
                            };
                            if (Current.Kind != ExprTokKind.RParen)
                            {
                                bool firstArg = true;
                                while (true)
                                {
                                    if (!firstArg)
                                    {
                                        parts.Add((", ", PosOf(Current), null));
                                    }
                                    firstArg = false;
                                    if (!ParseConditional(out LoweredNode argNode)) return false;
                                    parts.Add((null, default, argNode));
                                    if (Current.Kind == ExprTokKind.Comma)
                                    {
                                        _pos++;
                                        continue;
                                    }
                                    if (Current.Kind == ExprTokKind.RParen)
                                    {
                                        break;
                                    }
                                    return Fail("Expected ',' or ')' in function call.", Current.Start);
                                }
                            }
                            ExprTok rp = Current;
                            _pos++;
                            parts.Add((")", PosOf(rp), null));
                            node = Combine(false, parts.ToArray());
                            return true;
                        }
                        if (Current.Kind == ExprTokKind.Dot)
                        {
                            ExprTok dotTok = Current;
                            _pos++;
                            if (Current.Kind != ExprTokKind.Ident)
                            {
                                return Fail("Expected property identifier after '.'.", Current.Start);
                            }
                            ExprTok prop = Current;
                            _pos++;
                            node = Combine(false,
                                (null, default, identNode),
                                (".", PosOf(dotTok), null),
                                (null, default, NodeFromToken(prop)));
                            return true;
                        }
                        node = identNode;
                        return true;

                    default:
                        return Fail($"Expected expression operand, got '{tok.Raw}'.", tok.Start);
                }
            }
        }
    }
}
