namespace ScriptsBase.Checks;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using Utilities;

/// <summary>
///   Uses our custom special logic to do some rewriting in. Also does some checks that can't be automatically fixed
///   and just report errors.
/// </summary>
public class RewriteTool : CodeCheck
{
    private const string NoModifierPlacementType = "no modifier";

    private const string StartFileEnumerateFolder = "./";

    /// <summary>
    ///   Names that <see cref="System.ComponentModel.DescriptionAttribute"/> can be referred to with in code
    /// </summary>
    private static readonly IReadOnlyCollection<string> DescriptionAttributeNames =
    [
        "Description",
        "DescriptionAttribute",
        "System.ComponentModel.Description",
        "System.ComponentModel.DescriptionAttribute",
        "global::System.ComponentModel.Description",
        "global::System.ComponentModel.DescriptionAttribute",
    ];

    /// <summary>
    ///   Basic order of class members, see <see cref="Rewriter.MemberOrderComparer"/> for the full implementation
    ///   of the rules
    /// </summary>
    private static readonly IReadOnlyCollection<string> ModifiersOrder =
    [
        "public",
        NoModifierPlacementType,
        "internal",

        // TODO: this might not work (due to being multiple tokens)
        // this is technically an allowed modifier but we don't use this anywhere, see the TODO comment below
        "protected internal",
        "protected",
        "private",
    ];

    /// <summary>
    ///   This specifies the order of these types of members that can be contained in a class
    /// </summary>
    private static readonly IReadOnlyCollection<SyntaxKind> SyntaxTypeOrder =
    [
        SyntaxKind.FieldDeclaration,
        SyntaxKind.ConstructorDeclaration,
        SyntaxKind.DestructorDeclaration,
        SyntaxKind.DelegateDeclaration,
        SyntaxKind.EventFieldDeclaration,
        SyntaxKind.InterfaceDeclaration,
        SyntaxKind.EnumDeclaration,
        SyntaxKind.PropertyDeclaration,
        SyntaxKind.ConversionOperatorDeclaration,
        SyntaxKind.OperatorDeclaration,
        SyntaxKind.IndexerDeclaration,
        SyntaxKind.MethodDeclaration,
        SyntaxKind.RecordDeclaration,
        SyntaxKind.RecordStructDeclaration,
        SyntaxKind.ClassDeclaration,
        SyntaxKind.StructDeclaration,
    ];

    /// <summary>
    ///   Orders some methods specifically based on their names. Lower values are first.
    ///   0 is default when nothing matches.
    /// </summary>
    private static readonly IReadOnlyCollection<(Regex Regex, int Order)> OrderOfMethodNames =
    [
        (new Regex("^_Ready"), -100),
        (new Regex("^ResolveNodeReferences"), -99),
        (new Regex("^ResolveDerivedTypeNodeReferences"), -98),
        (new Regex("^_EnterTree"), -95),
        (new Regex("^_ExitTree"), -94),
        (new Regex("^Init"), -93),
        (new Regex("^_(Physics)?Process"), -7),
        (new Regex("^_Notification"), -5),
        (new Regex("^_Draw"), -4),
        (new Regex("^_Input$"), -3),
        (new Regex("^_UnhandledInput$"), -2),
        (new Regex("^_.*"), -1),

        (new Regex("^Equals?"), 40),
        (new Regex("^Clone.*"), 50),
        (new Regex("^Dispose"), 90),
        (new Regex("^Get(Visual)?HashCode"), 95),
        (new Regex("(Description|Detail)String$"), 99),
        (new Regex("^ToString"), 100),
    ];

    // Special ruleset to allow grouping static read callbacks with write methods next to each other
    private static readonly IReadOnlyCollection<(Regex Regex, int Order)> OrderOfMethodNamesWithStaticArchive =
    [
        (new Regex("^WriteToArchive"), -102),
        (new Regex("^ReadFromArchive"), -102),
        (new Regex("^_Ready"), -100),
        (new Regex("^ResolveNodeReferences"), -99),
        (new Regex("^ResolveDerivedTypeNodeReferences"), -98),
        (new Regex("^_EnterTree"), -95),
        (new Regex("^_ExitTree"), -94),
        (new Regex("^Init"), -93),
        (new Regex("^_(Physics)?Process"), -7),
        (new Regex("^_Notification"), -5),
        (new Regex("^_Draw"), -4),
        (new Regex("^_Input$"), -3),
        (new Regex("^_UnhandledInput$"), -2),
        (new Regex("^_.*"), -1),

        (new Regex("^Equals?"), 40),
        (new Regex("^Clone.*"), 50),
        (new Regex("^Dispose"), 90),
        (new Regex("^Get(Visual)?HashCode"), 95),
        (new Regex("(Description|Detail)String$"), 99),
        (new Regex("^ToString"), 100),
    ];

    private static readonly Regex StaticWriteMethodRegex =
        new(@"\sstatic\s.*(WriteToArchive\(|ReadFromArchive\()", RegexOptions.Compiled);

    private static readonly Regex NonStaticWriteMethodRegex =
        new(@"\s(WriteToArchive\(|ReadFromArchive\()", RegexOptions.Compiled);

    public override async Task Run(CodeCheckRun runData, CancellationToken cancellationToken)
    {
        var ignored = await FileChecks.GenerateKnownToBeIgnoredExtensions("./");

        var files = FileChecks.EnumerateFilesRecursively(StartFileEnumerateFolder, runData)
            .Where(f => !ignored.Any(f.EndsWith))
            .Where(f => f.EndsWith(".cs")).ToList();

        if (files.Count < 1)
        {
            runData.OutputTextWithMutex("No files to check with rewrite tool");
            return;
        }

        var mutex = runData.BuildMutex;

        await mutex.WaitAsync(cancellationToken);
        try
        {
            foreach (var file in files)
            {
                if (!await RunOnFile(file, runData, cancellationToken))
                {
                    // As we don't have a writer for writing the filename when we find the first error, we put an extra
                    // newline out here to give more spacing if there are errors from multiple files
                    runData.ReportError($"Code rewrite did changes (see above) in file: {file}\n");
                }
            }
        }
        finally
        {
            mutex.Release();
        }
    }

    private async Task<bool> RunOnFile(string file, CodeCheckRun runData, CancellationToken cancellationToken)
    {
        var text = await File.ReadAllBytesAsync(file, cancellationToken);

        var sourceText = SourceText.From(text, text.Length, Encoding.UTF8);
        var syntaxTree = CSharpSyntaxTree.ParseText(sourceText, new CSharpParseOptions(), file, cancellationToken);

        var oldRoot = await syntaxTree.GetRootAsync(cancellationToken);

        var rewriter = new Rewriter(runData, sourceText, file);

        var newRoot = rewriter.Visit(oldRoot);

        // When the rewriter changes something the identity of the root node changes, which we can simply check like
        // this to detect when changes are made
        if (newRoot == oldRoot)
        {
            // No changes
            return true;
        }

        // Write the changed file over the existing one
        var tempFile = file + ".tmp";

        await File.WriteAllTextAsync(tempFile, newRoot.ToFullString(), Encoding.UTF8, cancellationToken);
        File.Move(tempFile, file, true);

        return false;
    }

    private sealed class Rewriter(CodeCheckRun runData, SourceText sourceText, string file) : CSharpSyntaxRewriter
    {
        private readonly bool usesArchiveMethods = DetectStaticArchive(sourceText);

        private bool inInterface;

        public override SyntaxNode? VisitInterfaceDeclaration(InterfaceDeclarationSyntax node)
        {
            inInterface = true;

            var result = base.VisitInterfaceDeclaration(node);

            inInterface = false;

            return result;
        }

        public override SyntaxNode? VisitMethodDeclaration(MethodDeclarationSyntax node)
        {
            if (!inInterface || node.Modifiers.Count >= 1 || node.Body != null || node.ExpressionBody != null)
                return base.VisitMethodDeclaration(node);

            runData.OutputTextWithMutex(
                $"{GetLocation(node.Span)} had an interface method with missing access modifiers");

            var (publicToken, returnType) = CopyTriviaForPrependedNode(CreatePublicToken(), node.ReturnType);

            var newNode = SyntaxFactory.MethodDeclaration(node.AttributeLists, new SyntaxTokenList(publicToken),
                returnType, node.ExplicitInterfaceSpecifier, node.Identifier, node.TypeParameterList,
                node.ParameterList, node.ConstraintClauses, node.Body, node.ExpressionBody, node.SemicolonToken);

            return newNode;
        }

        public override SyntaxNode? VisitPropertyDeclaration(PropertyDeclarationSyntax node)
        {
            if (!inInterface || node.Modifiers.Count >= 1 || node.ExpressionBody != null ||
                (node.AccessorList is { } accessorList &&
                    accessorList.Accessors.Any(accessor => accessor.Body != null || accessor.ExpressionBody != null)))
            {
                return base.VisitPropertyDeclaration(node);
            }

            runData.OutputTextWithMutex(
                $"{GetLocation(node.Span)} had an interface property with missing access modifiers");

            var (publicToken, type) = CopyTriviaForPrependedNode(CreatePublicToken(), node.Type);

            var newNode = SyntaxFactory.PropertyDeclaration(node.AttributeLists, new SyntaxTokenList(publicToken),
                type, node.ExplicitInterfaceSpecifier, node.Identifier, node.AccessorList, node.ExpressionBody,
                node.Initializer, node.SemicolonToken);

            return newNode;
        }

        /// <summary>
        ///   Checks that if any enum member has a description attribute, then all of them have one. Enums with
        ///   descriptions are used for translated text, so a member missing one causes a runtime error when its
        ///   text is needed. This only reports errors as the missing descriptions can't be automatically generated.
        /// </summary>
        public override SyntaxNode? VisitEnumDeclaration(EnumDeclarationSyntax node)
        {
            var missing = new List<string>();
            var hasDescriptions = false;

            foreach (var member in node.Members)
            {
                if (HasDescriptionAttribute(member))
                {
                    hasDescriptions = true;
                }
                else
                {
                    missing.Add(member.Identifier.ToString());
                }
            }

            if (hasDescriptions && missing.Count > 0)
            {
                runData.ReportError($"{file}: {GetLocation(node.Span)} has enum \"{node.Identifier.ToString()}\" " +
                    "where some members have a Description attribute but the following members don't: " +
                    string.Join(", ", missing));
            }

            return base.VisitEnumDeclaration(node);
        }

        /// <summary>
        ///   Handles checking that class members are in the correct order
        /// </summary>
        public override SyntaxNode? VisitClassDeclaration(ClassDeclarationSyntax node)
        {
            // Because the SyntaxList builder modifies the node identities, we need to create this temporary list
            // to be able to compare if the order changed or not
            var newOrder = node.Members.Order(new MemberOrderComparer(usesArchiveMethods)).ToList();

            // Skip any further processing if the order is the same
            if (newOrder.SequenceEqual(node.Members))
                return base.VisitClassDeclaration(node);

            if (newOrder.Count != node.Members.Count)
                throw new Exception("Member reordering somehow lost a member");

            var reordered = new SyntaxList<MemberDeclarationSyntax>(newOrder);

            runData.OutputTextWithMutex(
                $"{GetLocation(node.Span)} has class \"{node.Identifier.ToString()}\" with members in incorrect order");

            var expected = MemberDeclarationsToTextList(reordered);
            var current = MemberDeclarationsToTextList(node.Members);

            if (expected == current)
            {
                // This indicates a problem in the order comparison
                runData.OutputWarningWithMutex("Expected and current order string representations are the same. " +
                    "This indicates a bug in the formatting tool.");
            }

            runData.OutputTextWithMutex($"Expected order:\n{expected}\nBut current order is:\n{current}");

            runData.OutputTextWithMutex(
                "Note: reordering may not properly move all related comments or pragmas, so please verify " +
                "the reordering is fully correct before committing");

            var newClass = SyntaxFactory.ClassDeclaration(node.AttributeLists, node.Modifiers, node.Keyword,
                node.Identifier, node.TypeParameterList, node.BaseList, node.ConstraintClauses, node.OpenBraceToken,
                reordered, node.CloseBraceToken, node.SemicolonToken);

            return base.VisitClassDeclaration(newClass);
        }

        private static string MemberDeclarationsToTextList(IEnumerable<MemberDeclarationSyntax> members)
        {
            var stringBuilder = new StringBuilder();

            var first = true;
            foreach (var memberDeclarationSyntax in members)
            {
                if (!first)
                    stringBuilder.Append('\n');

                first = false;

                var name = GetNameFromMemberDeclaration(memberDeclarationSyntax);
                stringBuilder.Append($" - {name}");
            }

            if (stringBuilder.Length < 1)
                stringBuilder.Append(" - all members of unknown type to display names");

            return stringBuilder.ToString();
        }

        private static string GetNameFromMemberDeclaration(MemberDeclarationSyntax memberDeclarationSyntax)
        {
            return memberDeclarationSyntax switch
            {
                FieldDeclarationSyntax fieldSyntax => fieldSyntax.Declaration.Variables.FirstOrDefault()
                    ?.Identifier.ToString() ?? "unknown variable name",
                MethodDeclarationSyntax methodSyntax => methodSyntax.Identifier.ToString(),
                PropertyDeclarationSyntax propertySyntax => propertySyntax.Identifier.ToString(),
                ClassDeclarationSyntax classSyntax => classSyntax.Identifier.ToString(),
                StructDeclarationSyntax structSyntax => structSyntax.Identifier.ToString(),
                RecordDeclarationSyntax recordSyntax => recordSyntax.Identifier.ToString(),
                InterfaceDeclarationSyntax interfaceSyntax => interfaceSyntax.Identifier.ToString(),
                DelegateDeclarationSyntax delegateSyntax => delegateSyntax.Identifier.ToString(),
                ConstructorDeclarationSyntax constructorSyntax => constructorSyntax.Identifier.ToString(),
                EnumDeclarationSyntax enumDeclaration => enumDeclaration.Identifier.ToString(),
                EventFieldDeclarationSyntax eventFieldSyntax => eventFieldSyntax.Declaration.Variables.FirstOrDefault()
                    ?.Identifier.ToString() ?? "unknown event field name",
                ConversionOperatorDeclarationSyntax conversionOperatorSyntax =>
                    $"conversion operator {conversionOperatorSyntax.Type}" +
                    $"{conversionOperatorSyntax.ParameterList.ToString()}",
                OperatorDeclarationSyntax operatorSyntax =>
                    $"operator {operatorSyntax.OperatorToken}{operatorSyntax.ParameterList.ToString()}",
                IndexerDeclarationSyntax indexerSyntax =>
                    $"{indexerSyntax.ThisKeyword}{indexerSyntax.ParameterList.ToString()}",
                _ => $"Unknown member of kind: {memberDeclarationSyntax.Kind()}",
            };
        }

        private static bool HasDescriptionAttribute(EnumMemberDeclarationSyntax member)
        {
            foreach (var attributeList in member.AttributeLists)
            {
                foreach (var attribute in attributeList.Attributes)
                {
                    if (DescriptionAttributeNames.Contains(attribute.Name.ToString()))
                        return true;
                }
            }

            return false;
        }

        private static bool DetectStaticArchive(SourceText source)
        {
            var hasStaticWriteMethods = false;
            var hasNonStaticWriteMethods = false;

            // TODO: find a more efficient way to get the text?
            foreach (var line in source.Lines)
            {
                if (StaticWriteMethodRegex.IsMatch(line.ToString()))
                {
                    hasStaticWriteMethods = true;

                    if (hasStaticWriteMethods && hasNonStaticWriteMethods)
                        return true;
                }
                else if (NonStaticWriteMethodRegex.IsMatch(line.ToString()))
                {
                    hasNonStaticWriteMethods = true;

                    if (hasStaticWriteMethods && hasNonStaticWriteMethods)
                        return true;
                }
            }

            return false;
        }

        private static SyntaxToken CreatePublicToken()
        {
            return SyntaxFactory.Token(SyntaxKind.PublicKeyword);
        }

        private static (T1 NewNode, T2 OldNode) CopyTriviaForPrependedNode<T1, T2>(T1 newNode, T2 oldNode)
            where T1 : SyntaxNode
            where T2 : SyntaxNode
        {
            var singleSpaceTrivia = SyntaxFactory.SyntaxTrivia(SyntaxKind.WhitespaceTrivia, " ");

            return (newNode.WithLeadingTrivia(oldNode.GetLeadingTrivia()),
                oldNode.WithLeadingTrivia(singleSpaceTrivia));
        }

        private static (SyntaxToken NewNode, T2 OldNode) CopyTriviaForPrependedNode<T2>(SyntaxToken newNode, T2 oldNode)
            where T2 : SyntaxNode
        {
            var singleSpaceTrivia = SyntaxFactory.SyntaxTrivia(SyntaxKind.WhitespaceTrivia, " ");

            return (newNode.WithLeadingTrivia(oldNode.GetLeadingTrivia()),
                oldNode.WithLeadingTrivia(singleSpaceTrivia));
        }

        private string GetLocation(TextSpan span)
        {
            return $"Line {sourceText.Lines.GetLinePosition(span.Start).Line + 1}";
        }

        private sealed class MemberOrderComparer(bool hasStaticWriteMethods) : IComparer<MemberDeclarationSyntax>
        {
            public int Compare(MemberDeclarationSyntax? x, MemberDeclarationSyntax? y)
            {
                if (x == null || y == null)
                    throw new ArgumentNullException();

                if (x.Equals(y))
                    return 0;

                // Compare first based on the member type to get the rough sections down
                var xKindIndex = SyntaxTypeOrder.IndexOf(x.Kind());
                var yKindIndex = SyntaxTypeOrder.IndexOf(y.Kind());

                if (xKindIndex != -1 && yKindIndex != -1)
                {
                    if (xKindIndex < yKindIndex)
                        return -1;

                    if (xKindIndex > yKindIndex)
                        return 1;
                }

                // Compare access modifiers next
                int xIndex;
                if (x.Modifiers.Count > 0 && y.Modifiers.Count > 0)
                {
                    // TODO: special case for internal and protected at the same time
                    xIndex = ModifiersOrder.IndexOf(x.Modifiers.Select(m => m.ToString())
                        .FirstOrDefault(m => ModifiersOrder.Contains(m)));
                }
                else
                {
                    // No modifier is by default at this point
                    xIndex = ModifiersOrder.IndexOf(NoModifierPlacementType);
                }

                int yIndex;
                if (y.Modifiers.Count > 0)
                {
                    yIndex = ModifiersOrder.IndexOf(y.Modifiers.Select(m => m.ToString())
                        .FirstOrDefault(m => ModifiersOrder.Contains(m)));
                }
                else
                {
                    yIndex = ModifiersOrder.IndexOf(NoModifierPlacementType);
                }

                // An explicit interface implementation has no access modifier. Keep it equal to explicitly-modified
                // members instead of letting the asymmetric no-modifier fallback affect the result based on operand
                // order. Name ordering is disabled for this mixed case below.
                if (IsExplicitInterfaceMethod(x) && y.Modifiers.Count > 0)
                {
                    xIndex = yIndex;
                }
                else if (IsExplicitInterfaceMethod(y) && x.Modifiers.Count > 0)
                {
                    yIndex = xIndex;
                }

                if (xIndex < yIndex)
                    return -1;

                if (xIndex > yIndex)
                    return 1;

                // Compare other than access modifiers next
                var xConst = x.Modifiers.Any(m => m.IsKind(SyntaxKind.ConstKeyword));
                var yConst = y.Modifiers.Any(m => m.IsKind(SyntaxKind.ConstKeyword));

                if (xConst && !yConst)
                    return -1;

                if (!xConst && yConst)
                    return 1;

                var xStatic = x.Modifiers.Any(m => m.IsKind(SyntaxKind.StaticKeyword));
                var yStatic = y.Modifiers.Any(m => m.IsKind(SyntaxKind.StaticKeyword));

                if (xStatic && !yStatic)
                    return -1;

                if (!xStatic && yStatic)
                    return 1;

                var xReadOnly = x.Modifiers.Any(m => m.IsKind(SyntaxKind.ReadOnlyKeyword));
                var yReadOnly = y.Modifiers.Any(m => m.IsKind(SyntaxKind.ReadOnlyKeyword));

                if (xReadOnly && !yReadOnly)
                    return -1;

                if (!xReadOnly && yReadOnly)
                    return 1;

                // Modifiers are all the same, compare some special names
                if (x is MethodDeclarationSyntax xMethod && y is MethodDeclarationSyntax yMethod &&
                    x.Modifiers.Count > 0 == y.Modifiers.Count > 0)
                {
                    var xName = GetMethodName(xMethod);
                    var yName = GetMethodName(yMethod);

                    var xPriority = GetActiveNames(xStatic).FirstOrDefault(t => t.Regex.IsMatch(xName), (null!, 0))
                        .Order;
                    var yPriority = GetActiveNames(yStatic).FirstOrDefault(t => t.Regex.IsMatch(yName), (null!, 0))
                        .Order;

                    if (xPriority < yPriority)
                        return -1;

                    if (xPriority > yPriority)
                        return 1;
                }

                // Everything we check for is equal
                return 0;
            }

            private static string GetMethodName(MethodDeclarationSyntax method)
            {
                // Explicit interface implementations have no access modifier. Include their interface name so that
                // a method such as IArchiveLayoutInitializer.InitializeFromArchive doesn't match the ^Init rule as
                // if it were an ordinary Initialize method.
                var interfacePrefix = method.ExplicitInterfaceSpecifier?.ToString();
                return interfacePrefix == null ?
                    method.Identifier.ToString() :
                    $"{interfacePrefix}.{method.Identifier}";
            }

            private static bool IsExplicitInterfaceMethod(MemberDeclarationSyntax member)
            {
                return member is MethodDeclarationSyntax { ExplicitInterfaceSpecifier: not null } &&
                    member.Modifiers.Count < 1;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private IReadOnlyCollection<(Regex Regex, int Order)> GetActiveNames(bool currentIsStatic)
            {
                // To allow free ordering of the static methods around the more forced other category, this check is
                // like this to enable the extra weight rules
                if (hasStaticWriteMethods && !currentIsStatic)
                    return OrderOfMethodNamesWithStaticArchive;

                return OrderOfMethodNames;
            }
        }
    }
}
