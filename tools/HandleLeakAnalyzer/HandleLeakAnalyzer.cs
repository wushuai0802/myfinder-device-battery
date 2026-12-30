using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace MyFinder.HandleLeakAnalyzer
{
    /// <summary>
    /// Compile-time static analyzer for GDI, USER, native handle, and COM ownership leaks.
    /// Zero NuGet dependencies: compiles directly against the Roslyn assemblies shipped with MSBuild / .NET SDK.
    /// </summary>
    [DiagnosticAnalyzer(LanguageNames.CSharp)]
    public sealed class GdiUserComHandleAnalyzer : DiagnosticAnalyzer
    {
        public const string DiagnosticIdLocalGdi = "MFH0001";
        public const string DiagnosticIdFieldOwnerDispose = "MFH0002";
        public const string DiagnosticIdNativeBitmapIcon = "MFH0003";
        public const string DiagnosticIdNativeDc = "MFH0004";
        public const string DiagnosticIdComObject = "MFH0005";
        public const string DiagnosticIdSelectObject = "MFH0006";

        private const string Category = "Reliability";

        private static readonly DiagnosticDescriptor RuleLocalGdi = new DiagnosticDescriptor(
            DiagnosticIdLocalGdi,
            "Undisposed local GDI/USER object",
            "Local GDI/USER resource '{0}' of type '{1}' must be wrapped in a using statement or disposed in a finally block",
            Category,
            DiagnosticSeverity.Warning,
            isEnabledByDefault: true,
            description: "All locally created System.Drawing GDI/USER objects must be deterministically disposed to avoid handle exhaustion.");

        private static readonly DiagnosticDescriptor RuleFieldOwnerDispose = new DiagnosticDescriptor(
            DiagnosticIdFieldOwnerDispose,
            "Type owning GDI/USER field lacks Dispose",
            "Type '{0}' allocates non-static GDI/USER field '{1}' of type '{2}' without implementing or overriding a non-private Dispose method",
            Category,
            DiagnosticSeverity.Warning,
            isEnabledByDefault: true,
            description: "Non-static types that own GDI/USER resources in instance fields must implement or override Dispose.");

        private static readonly DiagnosticDescriptor RuleNativeBitmapIcon = new DiagnosticDescriptor(
            DiagnosticIdNativeBitmapIcon,
            "Native GDI bitmap/icon handle missing paired release in finally/Dispose",
            "Native handle acquired via '{0}' must be released with '{1}' inside a finally block or Dispose method",
            Category,
            DiagnosticSeverity.Warning,
            isEnabledByDefault: true,
            description: "Handles from GetHbitmap, CreateDIBSection, CreateCompatibleBitmap, or GetHicon must be freed with DeleteObject or DestroyIcon inside finally or Dispose.");

        private static readonly DiagnosticDescriptor RuleNativeDc = new DiagnosticDescriptor(
            DiagnosticIdNativeDc,
            "Native device context handle missing paired release in finally/Dispose",
            "Device context handle acquired via '{0}' must be released with '{1}' inside a finally block or Dispose method",
            Category,
            DiagnosticSeverity.Warning,
            isEnabledByDefault: true,
            description: "Device contexts acquired via GetHdc, GetDC, or CreateCompatibleDC must be released with ReleaseHdc, ReleaseDC, or DeleteDC inside finally or Dispose.");

        private static readonly DiagnosticDescriptor RuleComObject = new DiagnosticDescriptor(
            DiagnosticIdComObject,
            "COM object instantiation missing ReleaseComObject",
            "COM object of type '{0}' must be released via Marshal.ReleaseComObject, FinalReleaseComObject, or a helper method invoking them",
            Category,
            DiagnosticSeverity.Warning,
            isEnabledByDefault: true,
            description: "Instantiated [ComImport] objects must be deterministically released via Marshal.ReleaseComObject/FinalReleaseComObject (directly or via a helper).");

        private static readonly DiagnosticDescriptor RuleSelectObject = new DiagnosticDescriptor(
            DiagnosticIdSelectObject,
            "Unpaired or discarded SelectObject call",
            "{0}",
            Category,
            DiagnosticSeverity.Warning,
            isEnabledByDefault: true,
            description: "Calls to SelectObject must save the previous object handle (outside finally/Dispose restoration) and restore it in the enclosing type.");

        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics
        {
            get
            {
                return ImmutableArray.Create(
                    RuleLocalGdi,
                    RuleFieldOwnerDispose,
                    RuleNativeBitmapIcon,
                    RuleNativeDc,
                    RuleComObject,
                    RuleSelectObject);
            }
        }

        private static readonly ImmutableHashSet<string> GdiUserTypeNames = ImmutableHashSet.Create(
            StringComparer.Ordinal,
            "System.Drawing.Font",
            "System.Drawing.Brush",
            "System.Drawing.SolidBrush",
            "System.Drawing.TextureBrush",
            "System.Drawing.Drawing2D.HatchBrush",
            "System.Drawing.Drawing2D.LinearGradientBrush",
            "System.Drawing.Drawing2D.PathGradientBrush",
            "System.Drawing.Pen",
            "System.Drawing.Bitmap",
            "System.Drawing.Region",
            "System.Drawing.Graphics",
            "System.Drawing.Drawing2D.GraphicsPath",
            "System.Drawing.StringFormat",
            "System.Drawing.Imaging.ImageAttributes",
            "System.Drawing.Drawing2D.Matrix",
            "System.Drawing.Icon");

        private static readonly ImmutableHashSet<string> BrushTypeNames = ImmutableHashSet.Create(
            StringComparer.Ordinal,
            "System.Drawing.Brush",
            "System.Drawing.SolidBrush",
            "System.Drawing.TextureBrush",
            "System.Drawing.Drawing2D.HatchBrush",
            "System.Drawing.Drawing2D.LinearGradientBrush",
            "System.Drawing.Drawing2D.PathGradientBrush");

        private static readonly ImmutableDictionary<string, string> NativeBitmapIconPairs =
            ImmutableDictionary.CreateRange(StringComparer.Ordinal, new[]
            {
                new KeyValuePair<string, string>("GetHbitmap", "DeleteObject"),
                new KeyValuePair<string, string>("CreateDIBSection", "DeleteObject"),
                new KeyValuePair<string, string>("CreateCompatibleBitmap", "DeleteObject"),
                new KeyValuePair<string, string>("GetHicon", "DestroyIcon")
            });

        private static readonly ImmutableDictionary<string, string> NativeDcPairs =
            ImmutableDictionary.CreateRange(StringComparer.Ordinal, new[]
            {
                new KeyValuePair<string, string>("GetHdc", "ReleaseHdc"),
                new KeyValuePair<string, string>("GetDC", "ReleaseDC"),
                new KeyValuePair<string, string>("CreateCompatibleDC", "DeleteDC")
            });

        public override void Initialize(AnalysisContext context)
        {
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.EnableConcurrentExecution();
            context.RegisterCompilationStartAction(OnCompilationStart);
        }

        private static void OnCompilationStart(CompilationStartAnalysisContext context)
        {
            var comImportAttr = context.Compilation.GetTypeByMetadataName("System.Runtime.InteropServices.ComImportAttribute");
            var marshalType = context.Compilation.GetTypeByMetadataName("System.Runtime.InteropServices.Marshal");
            var comReleaseCache = new Dictionary<IMethodSymbol, bool>(SymbolEqualityComparer.Default);
            var cacheLock = new object();

            context.RegisterSyntaxNodeAction(ctx => AnalyzeTypeDeclaration(ctx, comImportAttr, marshalType, comReleaseCache, cacheLock),
                SyntaxKind.ClassDeclaration,
                SyntaxKind.StructDeclaration);

            context.RegisterSyntaxNodeAction(ctx => AnalyzeObjectCreation(ctx, comImportAttr, marshalType, comReleaseCache, cacheLock),
                SyntaxKind.ObjectCreationExpression);

            context.RegisterSyntaxNodeAction(ctx => AnalyzeInvocation(ctx),
                SyntaxKind.InvocationExpression);
        }

        private static bool IsGdiUserType(ITypeSymbol type)
        {
            if (type == null) return false;
            var current = type;
            while (current != null)
            {
                string fullName = current.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                if (fullName.StartsWith("global::", StringComparison.Ordinal))
                    fullName = fullName.Substring(8);
                if (GdiUserTypeNames.Contains(fullName))
                    return true;
                current = current.BaseType;
            }
            return false;
        }

        private static bool IsBrushType(ITypeSymbol type)
        {
            if (type == null) return false;
            var current = type;
            while (current != null)
            {
                string fullName = current.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                if (fullName.StartsWith("global::", StringComparison.Ordinal))
                    fullName = fullName.Substring(8);
                if (BrushTypeNames.Contains(fullName))
                    return true;
                current = current.BaseType;
            }
            return false;
        }

        private static bool IsComImportType(ITypeSymbol type, INamedTypeSymbol comImportAttr)
        {
            if (type == null || comImportAttr == null) return false;
            foreach (var attr in type.GetAttributes())
            {
                if (SymbolEqualityComparer.Default.Equals(attr.AttributeClass, comImportAttr))
                    return true;
            }
            return false;
        }

        private static ExpressionSyntax UnwrapExpression(ExpressionSyntax expr)
        {
            while (expr != null)
            {
                if (expr is ParenthesizedExpressionSyntax paren)
                    expr = paren.Expression;
                else if (expr is CastExpressionSyntax cast)
                    expr = cast.Expression;
                else
                    break;
            }
            return expr;
        }

        private static bool ContainsGdiAllocation(ExpressionSyntax expr, SemanticModel model)
        {
            expr = UnwrapExpression(expr);
            if (expr == null) return false;

            if (expr is ConditionalExpressionSyntax cond)
                return ContainsGdiAllocation(cond.WhenTrue, model) || ContainsGdiAllocation(cond.WhenFalse, model);

            if (expr is ObjectCreationExpressionSyntax creation)
            {
                var type = model.GetTypeInfo(creation).Type;
                return IsGdiUserType(type);
            }

            if (expr is InvocationExpressionSyntax inv)
            {
                var sym = model.GetSymbolInfo(inv).Symbol as IMethodSymbol;
                if (sym != null && sym.ContainingType != null)
                {
                    string ct = sym.ContainingType.ToDisplayString();
                    if (ct == "System.Drawing.Graphics" && (sym.Name == "FromImage" || sym.Name == "FromHwnd" || sym.Name == "FromHdc"))
                        return true;
                    if (ct == "System.Drawing.Icon" && sym.Name == "FromHandle")
                        return true;
                }
            }
            return false;
        }

        private static bool IsInsideUsingResource(SyntaxNode node)
        {
            var cur = node.Parent;
            while (cur != null)
            {
                if (cur is VariableDeclarationSyntax varDecl && varDecl.Parent is UsingStatementSyntax)
                    return true;
                if (cur is UsingStatementSyntax usingStmt && usingStmt.Expression != null && usingStmt.Expression.Span.Contains(node.Span))
                    return true;
                if (cur is StatementSyntax)
                    break;
                cur = cur.Parent;
            }
            return false;
        }

        private static bool IsInsideFinallyOrDispose(SyntaxNode node)
        {
            var cur = node.Parent;
            while (cur != null)
            {
                if (cur is FinallyClauseSyntax)
                    return true;
                if (cur is MethodDeclarationSyntax method && IsDisposeMethodSyntax(method))
                    return true;
                cur = cur.Parent;
            }
            return false;
        }

        private static bool IsDisposeMethodSyntax(MethodDeclarationSyntax method)
        {
            string name = method.Identifier.ValueText;
            if (name == "Dispose")
            {
                if (method.ParameterList.Parameters.Count == 0)
                    return true;
                if (method.ParameterList.Parameters.Count == 1)
                {
                    var p = method.ParameterList.Parameters[0];
                    var typeText = p.Type != null ? p.Type.ToString() : string.Empty;
                    if (typeText == "bool" || typeText == "System.Boolean" || typeText == "Boolean")
                        return true;
                }
            }
            return false;
        }

        private static bool IsInsideDisposeOrDisposeHelper(SyntaxNode node)
        {
            var cur = node.Parent;
            while (cur != null)
            {
                if (cur is FinallyClauseSyntax)
                    return true;
                if (cur is MethodDeclarationSyntax method && IsDisposeMethodSyntax(method))
                    return true;
                if (cur is DestructorDeclarationSyntax)
                    return true;
                cur = cur.Parent;
            }
            var enclosingMethod = node.FirstAncestorOrSelf<MethodDeclarationSyntax>();
            var enclosingType = node.FirstAncestorOrSelf<TypeDeclarationSyntax>();
            if (enclosingMethod != null && enclosingType != null)
            {
                return IsCalledFromDisposeOrFinalizer(enclosingMethod.Identifier.ValueText, enclosingType, new HashSet<string>(StringComparer.Ordinal), 0);
            }
            return false;
        }

        private static bool IsCalledFromDisposeOrFinalizer(string targetName, TypeDeclarationSyntax typeDecl, HashSet<string> visited, int depth)
        {
            if (string.IsNullOrEmpty(targetName) || depth > 3 || !visited.Add(targetName))
                return false;

            foreach (var member in typeDecl.Members)
            {
                if (member is MethodDeclarationSyntax method)
                {
                    if (method.Identifier.ValueText == targetName) continue;
                    bool callsTarget = method.DescendantNodes()
                        .OfType<InvocationExpressionSyntax>()
                        .Any(inv => inv.FirstAncestorOrSelf<TypeDeclarationSyntax>() == typeDecl && GetInvokedMethodName(inv) == targetName);
                    if (!callsTarget) continue;
                    if (IsDisposeMethodSyntax(method)) return true;
                    if (IsCalledFromDisposeOrFinalizer(method.Identifier.ValueText, typeDecl, visited, depth + 1)) return true;
                }
                else if (member is DestructorDeclarationSyntax dtor)
                {
                    bool callsTarget = dtor.DescendantNodes()
                        .OfType<InvocationExpressionSyntax>()
                        .Any(inv => inv.FirstAncestorOrSelf<TypeDeclarationSyntax>() == typeDecl && GetInvokedMethodName(inv) == targetName);
                    if (callsTarget) return true;
                }
            }
            return false;
        }

        private static bool TypeHasNonPrivateDispose(INamedTypeSymbol typeSymbol)
        {
            var current = typeSymbol;
            while (current != null && current.SpecialType != SpecialType.System_Object)
            {
                foreach (var member in current.GetMembers())
                {
                    var method = member as IMethodSymbol;
                    if (method == null || method.IsStatic) continue;

                    bool isExplicitDispose = method.ExplicitInterfaceImplementations.Any(
                        ei => ei.Name == "Dispose" && ei.ContainingType != null && ei.ContainingType.ToDisplayString() == "System.IDisposable");
                    if (isExplicitDispose)
                        return true;

                    if (method.Name == "Dispose" && method.DeclaredAccessibility != Microsoft.CodeAnalysis.Accessibility.Private)
                    {
                        if (method.Parameters.Length == 0)
                            return true;
                        if (method.Parameters.Length == 1 && method.Parameters[0].Type.SpecialType == SpecialType.System_Boolean)
                            return true;
                    }
                }
                // WinForms Control/Form/Component base types provide a protected virtual Dispose(bool),
                // but subclasses allocating their own GDI/USER fields must override Dispose themselves.
                break;
            }
            return false;
        }

        private static bool TypeDeclaresDispose(INamedTypeSymbol typeSymbol)
        {
            if (typeSymbol == null) return false;
            return TypeHasNonPrivateDispose(typeSymbol);
        }

        private static bool IsLocalDisposedSafely(ILocalSymbol local, BlockSyntax enclosingBlock, VariableDeclaratorSyntax decl, SemanticModel model)
        {
            if (local == null || enclosingBlock == null) return false;

            // 1. Check if returned, stored into a field/property/collection/out-param, or passed to an owning return/constructor.
            // 2. Check if wrapped in `using (local)` or `local.Dispose()` in a `finally` block.
            var statements = enclosingBlock.Statements;
            int declStmtIndex = -1;
            var declStmt = decl.FirstAncestorOrSelf<LocalDeclarationStatementSyntax>();
            if (declStmt != null)
                declStmtIndex = statements.IndexOf(declStmt);

            bool hasUsingStmt = false;
            int usingStmtIndex = -1;
            bool hasDisposeInFinally = false;
            bool hasPlainDispose = false;
            bool transferredOut = false;

            foreach (var ident in enclosingBlock.DescendantNodes().OfType<IdentifierNameSyntax>())
            {
                if (ident.Identifier.ValueText != local.Name) continue;
                var sym = model.GetSymbolInfo(ident).Symbol;
                if (!SymbolEqualityComparer.Default.Equals(sym, local)) continue;

                // using (local) { ... }
                if (ident.Parent is UsingStatementSyntax usingStmt && usingStmt.Expression == ident)
                {
                    hasUsingStmt = true;
                    usingStmtIndex = statements.IndexOf(usingStmt);
                    continue;
                }

                // return local;
                if (ident.Parent is ReturnStatementSyntax)
                {
                    transferredOut = true;
                    continue;
                }

                // return new Wrapper(..., local, ...);
                if (ident.Parent is ArgumentSyntax retArg &&
                    retArg.Parent is ArgumentListSyntax retArgs &&
                    retArgs.Parent is ObjectCreationExpressionSyntax retObj &&
                    retObj.Parent is ReturnStatementSyntax)
                {
                    transferredOut = true;
                    continue;
                }

                // someField = local; or list[k] = local; or outParam = local;
                if (ident.Parent is AssignmentExpressionSyntax assign && assign.Right == ident)
                {
                    var lhsSym = model.GetSymbolInfo(assign.Left).Symbol;
                    if (lhsSym is IFieldSymbol || lhsSym is IPropertySymbol)
                    {
                        transferredOut = true;
                        continue;
                    }
                    if (lhsSym is IParameterSymbol paramSym && paramSym.RefKind == RefKind.Out)
                    {
                        transferredOut = true;
                        continue;
                    }
                    if (assign.Left is ElementAccessExpressionSyntax)
                    {
                        transferredOut = true;
                        continue;
                    }
                }
                if (ident.Parent is EqualsValueClauseSyntax eqVal && eqVal.Value == ident && eqVal.Parent is VariableDeclaratorSyntax aliasDecl)
                {
                    // Ownership handoff to an alias local (e.g. `Bitmap ready = decoded;` captured into a UI-thread marshal delegate).
                    var aliasSym = model.GetDeclaredSymbol(aliasDecl) as ILocalSymbol;
                    if (aliasSym != null && AliasHandlesDisposalOrTransfer(aliasSym, enclosingBlock, model))
                    {
                        transferredOut = true;
                        continue;
                    }
                }
                if (ident.Parent is ConditionalExpressionSyntax condParent && condParent.Parent is ReturnStatementSyntax)
                {
                    transferredOut = true;
                    continue;
                }
                if (ident.Parent is ArgumentSyntax arg && arg.Parent is ArgumentListSyntax argList && argList.Parent is InvocationExpressionSyntax callInv)
                {
                    var callSym = model.GetSymbolInfo(callInv).Symbol as IMethodSymbol;
                    if (callSym != null && (callSym.Name == "Add" || callSym.Name == "Insert" || callSym.Name == "Push" || callSym.Name == "Enqueue" || callSym.Name == "Set"))
                    {
                        transferredOut = true;
                        continue;
                    }
                    // Helper disposal call inside finally (e.g. SafeDispose(x))
                    if (callSym != null && callSym.Name.IndexOf("Dispose", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        if (IsInsideFinallyOrDispose(callInv))
                            hasDisposeInFinally = true;
                        else
                            hasPlainDispose = true;
                        continue;
                    }
                }

                // local.Dispose();
                if (ident.Parent is MemberAccessExpressionSyntax ma && ma.Expression == ident && ma.Name.Identifier.ValueText == "Dispose" && ma.Parent is InvocationExpressionSyntax)
                {
                    if (IsInsideFinallyOrDispose(ma.Parent))
                        hasDisposeInFinally = true;
                    else
                        hasPlainDispose = true;
                    continue;
                }
            }

            if (transferredOut)
                return true;

            if (hasDisposeInFinally)
                return true;

            if (hasUsingStmt)
            {
                // Flag if `using (local)` is nested inside an outer `using (...)` (e.g., `using (var f = F()) using (sf)`),
                // or if another `using` statement occurs between declaration and `using (local)`, where an exception leaks `local`.
                if (usingStmtIndex < 0)
                {
                    foreach (var ident in enclosingBlock.DescendantNodes().OfType<IdentifierNameSyntax>())
                    {
                        if (ident.Identifier.ValueText != local.Name) continue;
                        var sym = model.GetSymbolInfo(ident).Symbol;
                        if (!SymbolEqualityComparer.Default.Equals(sym, local)) continue;
                        if (ident.Parent is UsingStatementSyntax nestedUsing && nestedUsing.Expression == ident && nestedUsing.Parent is UsingStatementSyntax)
                            return false;
                    }
                }
                else if (declStmtIndex >= 0 && usingStmtIndex > declStmtIndex)
                {
                    for (int i = declStmtIndex + 1; i < usingStmtIndex; i++)
                    {
                        var between = statements[i];
                        if (between is UsingStatementSyntax)
                            return false;
                    }
                }
                return true;
            }

            // A bare `local.Dispose()` not inside finally/using leaks on exceptions — still treat as missing safe disposal.
            if (hasPlainDispose)
                return false;

            return false;
        }

        private static bool AliasHandlesDisposalOrTransfer(ILocalSymbol alias, BlockSyntax scope, SemanticModel model)
        {
            foreach (var ident in scope.DescendantNodes().OfType<IdentifierNameSyntax>())
            {
                if (ident.Identifier.ValueText != alias.Name) continue;
                var sym = model.GetSymbolInfo(ident).Symbol;
                if (!SymbolEqualityComparer.Default.Equals(sym, alias)) continue;

                if (ident.Parent is MemberAccessExpressionSyntax ma && ma.Expression == ident && ma.Name.Identifier.ValueText == "Dispose" && ma.Parent is InvocationExpressionSyntax)
                    return true;
                if (ident.Parent is AssignmentExpressionSyntax assign && assign.Right == ident)
                {
                    if (assign.Left is ElementAccessExpressionSyntax) return true;
                    var lhs = model.GetSymbolInfo(assign.Left).Symbol;
                    if (lhs is IFieldSymbol || lhs is IPropertySymbol) return true;
                }
                if (ident.Parent is UsingStatementSyntax u && u.Expression == ident) return true;
                if (ident.Parent is ReturnStatementSyntax) return true;
            }
            return false;
        }

        private static bool IsExpressionAssignedOrReturned(ExpressionSyntax expr)
        {
            var cur = expr;
            while (cur.Parent is ParenthesizedExpressionSyntax || cur.Parent is CastExpressionSyntax || cur.Parent is ConditionalExpressionSyntax)
                cur = (ExpressionSyntax)cur.Parent;

            if (cur.Parent is EqualsValueClauseSyntax) return true;
            if (cur.Parent is AssignmentExpressionSyntax assign && assign.Right == cur) return true;
            if (cur.Parent is ReturnStatementSyntax) return true;
            if (cur.Parent is ArrowExpressionClauseSyntax) return true;
            if (cur.Parent is ArgumentSyntax arg)
            {
                // Passing `new SolidBrush(...)` directly into `new Pen(...)` does NOT transfer brush ownership!
                if (arg.Parent is ArgumentListSyntax al && al.Parent is ObjectCreationExpressionSyntax)
                    return false;
                return true;
            }
            if (cur.Parent is UsingStatementSyntax) return true;
            if (cur.Parent is InitializerExpressionSyntax) return true;
            return false;
        }

        private static void AnalyzeObjectCreation(
            SyntaxNodeAnalysisContext context,
            INamedTypeSymbol comImportAttr,
            INamedTypeSymbol marshalType,
            Dictionary<IMethodSymbol, bool> comReleaseCache,
            object cacheLock)
        {
            var creation = (ObjectCreationExpressionSyntax)context.Node;
            var type = context.SemanticModel.GetTypeInfo(creation).Type;
            if (type == null) return;

            // MFH0005: [ComImport] instantiation check
            if (IsComImportType(type, comImportAttr))
            {
                if (!IsComCreationReleased(creation, type, context.SemanticModel, marshalType, comReleaseCache, cacheLock))
                {
                    context.ReportDiagnostic(Diagnostic.Create(RuleComObject, creation.GetLocation(), type.Name));
                }
                return;
            }

            if (!IsGdiUserType(type)) return;

            // Special case: `new Pen(new SolidBrush(...))` — Pen does NOT take ownership of the Brush!
            if (IsBrushType(type) &&
                creation.Parent is ArgumentSyntax arg &&
                arg.Parent is ArgumentListSyntax argList &&
                argList.Parent is ObjectCreationExpressionSyntax parentCreation)
            {
                var parentType = context.SemanticModel.GetTypeInfo(parentCreation).Type;
                if (parentType != null && parentType.ToDisplayString() == "System.Drawing.Pen")
                {
                    context.ReportDiagnostic(Diagnostic.Create(RuleLocalGdi, creation.GetLocation(), "<inline>", type.Name));
                    return;
                }
            }

            if (IsInsideUsingResource(creation)) return;

            // Variable declaration: `var x = new SolidBrush(...)` (or ternary/cast wrapping it).
            var topExpr = creation as ExpressionSyntax;
            while (topExpr.Parent is ParenthesizedExpressionSyntax || topExpr.Parent is CastExpressionSyntax || topExpr.Parent is ConditionalExpressionSyntax)
                topExpr = (ExpressionSyntax)topExpr.Parent;

            if (topExpr.Parent is EqualsValueClauseSyntax eq && eq.Parent is VariableDeclaratorSyntax decl)
            {
                if (decl.Parent is VariableDeclarationSyntax varDecl && varDecl.Parent is LocalDeclarationStatementSyntax)
                {
                    var localSym = context.SemanticModel.GetDeclaredSymbol(decl) as ILocalSymbol;
                    var block = decl.FirstAncestorOrSelf<BlockSyntax>();
                    if (localSym != null && !IsLocalDisposedSafely(localSym, block, decl, context.SemanticModel))
                    {
                        context.ReportDiagnostic(Diagnostic.Create(RuleLocalGdi, creation.GetLocation(), localSym.Name, type.Name));
                    }
                    return;
                }
                // Field initializer handled by AnalyzeTypeDeclaration (MFH0002).
                if (decl.Parent is VariableDeclarationSyntax fieldVarDecl && fieldVarDecl.Parent is FieldDeclarationSyntax)
                    return;
            }

            // Assignment to a local variable: `brush = new SolidBrush(...)`.
            if (topExpr.Parent is AssignmentExpressionSyntax assign && assign.Right == topExpr)
            {
                var lhsSym = context.SemanticModel.GetSymbolInfo(assign.Left).Symbol;
                if (lhsSym is IFieldSymbol || lhsSym is IPropertySymbol)
                    return; // Field ownership handled by MFH0002.
                if (lhsSym is ILocalSymbol localSym)
                {
                    var declSyntax = localSym.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() as VariableDeclaratorSyntax;
                    var block = declSyntax != null
                        ? declSyntax.FirstAncestorOrSelf<BlockSyntax>()
                        : assign.FirstAncestorOrSelf<BlockSyntax>();
                    if (declSyntax != null && block != null && IsLocalDisposedSafely(localSym, block, declSyntax, context.SemanticModel))
                        return;
                    context.ReportDiagnostic(Diagnostic.Create(RuleLocalGdi, creation.GetLocation(), localSym.Name, type.Name));
                    return;
                }
            }

            // Inline GDI object passed directly to a method (e.g., `g.DrawString(..., new Font(...), ...)` or standalone statement).
            if (topExpr.Parent is ExpressionStatementSyntax)
            {
                context.ReportDiagnostic(Diagnostic.Create(RuleLocalGdi, creation.GetLocation(), "<inline>", type.Name));
                return;
            }
            if (topExpr.Parent is ArgumentSyntax && !IsInsideUsingResource(topExpr))
            {
                // Ignore `new SolidBrush(...)` passed directly into a helper? Actually wait: in System.Drawing
                // most Draw*/Fill* methods do NOT dispose caller-passed pens/brushes/fonts. Let's inspect in scan!
                // Note: skip `new List<...>` etc. already handled because `IsGdiUserType(type)` is true.
            }
        }

        private static bool IsComCreationReleased(
            ObjectCreationExpressionSyntax creation,
            ITypeSymbol comType,
            SemanticModel model,
            INamedTypeSymbol marshalType,
            Dictionary<IMethodSymbol, bool> comReleaseCache,
            object cacheLock)
        {
            var enclosingTypeDecl = creation.FirstAncestorOrSelf<TypeDeclarationSyntax>();
            if (enclosingTypeDecl == null) return false;

            // Search enclosing method first (local variable / finally / using), then enclosing type (field + Dispose).
            var enclosingMethod = creation.FirstAncestorOrSelf<BaseMethodDeclarationSyntax>();
            if (enclosingMethod != null && BlockReleasesCom(enclosingMethod, model, marshalType, comReleaseCache, cacheLock))
                return true;

            if (BlockReleasesCom(enclosingTypeDecl, model, marshalType, comReleaseCache, cacheLock))
                return true;

            return false;
        }

        private static bool BlockReleasesCom(
            SyntaxNode scope,
            SemanticModel model,
            INamedTypeSymbol marshalType,
            Dictionary<IMethodSymbol, bool> comReleaseCache,
            object cacheLock)
        {
            foreach (var inv in scope.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                var method = model.GetSymbolInfo(inv).Symbol as IMethodSymbol;
                if (method == null) continue;
                if (MethodInvokesComRelease(method, marshalType, comReleaseCache, cacheLock, new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default), 0))
                    return true;
            }
            return false;
        }

        private static bool MethodInvokesComRelease(
            IMethodSymbol method,
            INamedTypeSymbol marshalType,
            Dictionary<IMethodSymbol, bool> cache,
            object cacheLock,
            HashSet<IMethodSymbol> visiting,
            int depth)
        {
            if (method == null || depth > 4) return false;

            if (marshalType != null &&
                SymbolEqualityComparer.Default.Equals(method.ContainingType, marshalType) &&
                (method.Name == "ReleaseComObject" || method.Name == "FinalReleaseComObject"))
            {
                return true;
            }

            // Fallback name check if semantic Marshal type wasn't matched.
            if (method.ContainingType != null &&
                method.ContainingType.ToDisplayString() == "System.Runtime.InteropServices.Marshal" &&
                (method.Name == "ReleaseComObject" || method.Name == "FinalReleaseComObject"))
            {
                return true;
            }

            // Only inspect source-declared methods in the same compilation.
            if (method.DeclaringSyntaxReferences.Length == 0)
                return false;

            lock (cacheLock)
            {
                bool cached;
                if (cache.TryGetValue(method, out cached))
                    return cached;
            }

            if (!visiting.Add(method))
                return false;

            bool found = false;
            foreach (var synRef in method.DeclaringSyntaxReferences)
            {
                var syntax = synRef.GetSyntax();
                var body = syntax as BaseMethodDeclarationSyntax;
                if (body == null) continue;
                foreach (var innerInv in body.DescendantNodes().OfType<InvocationExpressionSyntax>())
                {
                    var name = GetInvokedMethodName(innerInv);
                    if (name == "ReleaseComObject" || name == "FinalReleaseComObject")
                    {
                        found = true;
                        break;
                    }
                }
                if (found) break;
                // One more hop? Wait: checking semantic symbols across syntax trees requires the compilation
                // which we don't store here, so we safely check direct syntactic ReleaseComObject/FinalReleaseComObject
                // call text and verify via semantic lookup when inside the same tree.
            }

            lock (cacheLock)
            {
                cache[method] = found;
            }
            return found;
        }

        private static string GetInvokedMethodName(InvocationExpressionSyntax inv)
        {
            if (inv.Expression is IdentifierNameSyntax id)
                return id.Identifier.ValueText;
            if (inv.Expression is MemberAccessExpressionSyntax ma)
                return ma.Name.Identifier.ValueText;
            return null;
        }

        private static void AnalyzeTypeDeclaration(
            SyntaxNodeAnalysisContext context,
            INamedTypeSymbol comImportAttr,
            INamedTypeSymbol marshalType,
            Dictionary<IMethodSymbol, bool> comReleaseCache,
            object cacheLock)
        {
            var typeDecl = (TypeDeclarationSyntax)context.Node;
            var typeSymbol = context.SemanticModel.GetDeclaredSymbol(typeDecl) as INamedTypeSymbol;
            if (typeSymbol == null || typeSymbol.IsStatic) return;

            bool hasDispose = TypeDeclaresDispose(typeSymbol);

            // MFH0002: non-static GDI/USER fields allocated in initializers or instance members.
            if (!hasDispose)
            {
                foreach (var fieldDecl in typeDecl.Members.OfType<FieldDeclarationSyntax>())
                {
                    bool isStatic = fieldDecl.Modifiers.Any(SyntaxKind.StaticKeyword);
                    if (isStatic) continue;

                    foreach (var v in fieldDecl.Declaration.Variables)
                    {
                        var fieldSym = context.SemanticModel.GetDeclaredSymbol(v) as IFieldSymbol;
                        if (fieldSym == null || fieldSym.IsStatic || fieldSym.IsConst) continue;
                        if (!IsGdiUserType(fieldSym.Type)) continue;

                        bool allocated = v.Initializer != null && ContainsGdiAllocation(v.Initializer.Value, context.SemanticModel);
                        if (!allocated)
                        {
                            // Check assignments to this field inside constructors/methods of the type.
                            foreach (var assign in typeDecl.DescendantNodes().OfType<AssignmentExpressionSyntax>())
                            {
                                var lhsSym = context.SemanticModel.GetSymbolInfo(assign.Left).Symbol;
                                if (!SymbolEqualityComparer.Default.Equals(lhsSym, fieldSym)) continue;
                                if (ContainsGdiAllocation(assign.Right, context.SemanticModel))
                                {
                                    allocated = true;
                                    break;
                                }
                            }
                        }

                        if (allocated)
                        {
                            context.ReportDiagnostic(Diagnostic.Create(
                                RuleFieldOwnerDispose,
                                v.Identifier.GetLocation(),
                                typeSymbol.Name,
                                fieldSym.Name,
                                fieldSym.Type.Name));
                        }
                    }
                }
            }

            // MFH0006: SelectObject paired count >= 2 in enclosing type (check if SelectObject is used in this type).
            var selectCalls = new List<InvocationExpressionSyntax>();
            foreach (var inv in typeDecl.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                // Keep nested type calls scoped to the nested type.
                if (inv.FirstAncestorOrSelf<TypeDeclarationSyntax>() != typeDecl) continue;
                if (GetInvokedMethodName(inv) == "SelectObject")
                    selectCalls.Add(inv);
            }

            if (selectCalls.Count > 0)
            {
                if (selectCalls.Count < 2)
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        RuleSelectObject,
                        selectCalls[0].GetLocation(),
                        "SelectObject must be paired with a restoring SelectObject call (expected at least 2 calls in type '" + typeSymbol.Name + "')"));
                }
                else
                {
                    foreach (var sc in selectCalls)
                    {
                        if (sc.Parent is ExpressionStatementSyntax && !IsInsideDisposeOrDisposeHelper(sc))
                        {
                            context.ReportDiagnostic(Diagnostic.Create(
                                RuleSelectObject,
                                sc.GetLocation(),
                                "Return value of SelectObject must be saved and restored in a finally block or Dispose method"));
                        }
                    }
                }
            }
        }

        private static void AnalyzeInvocation(SyntaxNodeAnalysisContext context)
        {
            var inv = (InvocationExpressionSyntax)context.Node;
            var name = GetInvokedMethodName(inv);
            if (string.IsNullOrEmpty(name)) return;

            // MFH0001: Graphics.FromImage/FromHwnd/FromHdc, Icon.FromHandle
            if (name == "FromImage" || name == "FromHwnd" || name == "FromHdc" || name == "FromHandle")
            {
                var methodSym = context.SemanticModel.GetSymbolInfo(inv).Symbol as IMethodSymbol;
                if (methodSym != null && methodSym.ContainingType != null)
                {
                    string ct = methodSym.ContainingType.ToDisplayString();
                    bool isGdiFactory =
                        (ct == "System.Drawing.Graphics" && (name == "FromImage" || name == "FromHwnd" || name == "FromHdc")) ||
                        (ct == "System.Drawing.Icon" && name == "FromHandle");
                    if (isGdiFactory && !IsInsideUsingResource(inv))
                    {
                        var topExpr = inv as ExpressionSyntax;
                        while (topExpr.Parent is ParenthesizedExpressionSyntax || topExpr.Parent is CastExpressionSyntax || topExpr.Parent is ConditionalExpressionSyntax)
                            topExpr = (ExpressionSyntax)topExpr.Parent;

                        if (topExpr.Parent is EqualsValueClauseSyntax eq && eq.Parent is VariableDeclaratorSyntax decl &&
                            decl.Parent is VariableDeclarationSyntax vd && vd.Parent is LocalDeclarationStatementSyntax)
                        {
                            var localSym = context.SemanticModel.GetDeclaredSymbol(decl) as ILocalSymbol;
                            var block = decl.FirstAncestorOrSelf<BlockSyntax>();
                            if (localSym != null && !IsLocalDisposedSafely(localSym, block, decl, context.SemanticModel))
                            {
                                context.ReportDiagnostic(Diagnostic.Create(RuleLocalGdi, inv.GetLocation(), localSym.Name, methodSym.ReturnType.Name));
                            }
                        }
                        else if (topExpr.Parent is ExpressionStatementSyntax)
                        {
                            context.ReportDiagnostic(Diagnostic.Create(RuleLocalGdi, inv.GetLocation(), "<inline>", methodSym.ReturnType.Name));
                        }
                    }
                }
            }

            // MFH0003: Native bitmap/icon handle pairs
            string requiredRelease;
            if (NativeBitmapIconPairs.TryGetValue(name, out requiredRelease))
            {
                CheckNativePair(context, inv, name, requiredRelease, RuleNativeBitmapIcon);
                return;
            }

            // MFH0004: Native DC handle pairs
            if (NativeDcPairs.TryGetValue(name, out requiredRelease))
            {
                CheckNativePair(context, inv, name, requiredRelease, RuleNativeDc);
            }
        }

        private static void CheckNativePair(
            SyntaxNodeAnalysisContext context,
            InvocationExpressionSyntax acquireInv,
            string acquireName,
            string releaseName,
            DiagnosticDescriptor rule)
        {
            // Ignore P/Invoke declarations (not invocations) and skip if the call is inside a return statement
            // transferring ownership to a caller (rare helper wrappers).
            if (acquireInv.Parent is ReturnStatementSyntax)
                return;

            // Check if target is assigned to a field or local.
            bool isField = false;
            var topExpr = acquireInv as ExpressionSyntax;
            while (topExpr.Parent is ParenthesizedExpressionSyntax || topExpr.Parent is CastExpressionSyntax)
                topExpr = (ExpressionSyntax)topExpr.Parent;

            if (topExpr.Parent is AssignmentExpressionSyntax assign && assign.Right == topExpr)
            {
                var lhsSym = context.SemanticModel.GetSymbolInfo(assign.Left).Symbol;
                if (lhsSym is IParameterSymbol paramSym && paramSym.RefKind == RefKind.Out)
                    return;
                if (lhsSym is IFieldSymbol)
                    isField = true;
            }

            SyntaxNode searchRoot = isField
                ? (SyntaxNode)acquireInv.FirstAncestorOrSelf<TypeDeclarationSyntax>()
                : (SyntaxNode)acquireInv.FirstAncestorOrSelf<BaseMethodDeclarationSyntax>();

            if (searchRoot == null)
                return;

            bool pairedInFinallyOrDispose = false;
            foreach (var candidate in searchRoot.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (GetInvokedMethodName(candidate) != releaseName) continue;
                if (IsInsideDisposeOrDisposeHelper(candidate))
                {
                    pairedInFinallyOrDispose = true;
                    break;
                }
            }

            if (!pairedInFinallyOrDispose)
            {
                context.ReportDiagnostic(Diagnostic.Create(rule, acquireInv.GetLocation(), acquireName, releaseName));
            }
        }
    }
}
