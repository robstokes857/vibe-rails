# MintLint

MintLint measures and grades maintainability signals for supported source languages.
The metric thresholds and weights live in [ScoringProfile](Scoring/ScoringProfile.cs).
[ScoreCalculator](Scoring/ScoreCalculator.cs) implements category aggregation, the file
roll-up, letter grades and ratings.

## Analysis limits

Pass a cancellation token to `SourceOutline.Read` or set `MintLintOptions.CancellationToken`
for analysis. Each file has one budget for indexed token visits and repeated span lookups,
including the metric passes. The budget allows 65,536 visits plus 160 per token, up to
128 million. C# type bodies allow 128 levels. Exceeding either limit raises
`MintLintWorkLimitException` so a caller cannot mistake incomplete metrics for a passing grade.
The repository map keeps the file node and reports missing symbol details.

The parser keeps only complete import names up to 65,536 characters each and 262,144
characters total per file. The mapper also limits expanded module evidence separately.
`SourceOutline.ImportEvidenceTruncated` reports either kind of omission.

## What a grade means

- A measurement past its warning limit is a **problem**; at its critical limit it is
  critical. Each pair of limits marks roughly the worst tenth and the worst few percent
  of real functions, types or files (the journal has the distributions).
- **One critical measurement fails the file.** A full-weight category at its critical
  limit scores 60 concern: health 40, grade F. Each further category at its critical
  limit raises the score, so a file that is wrong four ways outranks one wrong one way.
- **Nothing past a limit means A or B.** A grade of C or lower always comes with a
  finding, so a failed minimum grade can always say what to change.
- Health is 100 minus concern: A from 90, B from 80, C from 70, D from 55, otherwise F.
  Ratings follow the grade: Clean (A, B), Okay (C), NeedsWork (D), AtRisk (F).
  `OverallScore.Grade` and `ScoreCalculator.HealthFor` are the one table; VibeRails'
  `Code quality minimum` rule and lane checks read it.
- The overall grade of a scan is the mean of its files **weighted by lines of code**.
- Test files ([TestFileConvention](TestFileConvention.cs)) are not graded on cohesion or
  on hard-coded and ambient dependencies (`ScoringProfile.NotScoredInTests`).
- `FileScore.Findings` lists every function, type and file-level measurement past a
  limit, one per declaration, worst first. A category keeps only the worst value of each
  metric; the findings name each declaration to fix.

Why those numbers are what they are is the tuning journal, kept in the private
`vibe-books` repository at
[mintlint/MintLintAlgo.md](../../vibe-books/mintlint/MintLintAlgo.md) with sibling
checkouts. Read it before changing grading and record the change there: the
aggregation knobs are tuned against hand-computed fixture values in
`Tests/MintLintTests`, so a change that looks local to `ScoreCalculator` moves
numbers the tests assert by hand.

## Change-scoped grading

Git Guard, the `Code quality minimum` rule, lane checks and the Code quality changes scan
grade a change, not whole files. [ChangeAnalyzer](ChangeAnalyzer.cs) decides what is
measured, from each file's current text, the lines the change added with their line
numbers, and the text before:

1. VibeRails asks Git for a zero-context patch for the staged, working-tree, unpushed or
   committed comparison.
2. **Added lines** are measured for size, dependencies, duplication, the maintainability
   index and types. Removed lines are never scored; a removal-only edit produces no
   file score. New files are entirely added and are analyzed in full.
3. **A function the change created** is measured whole, at its real line.
4. **A function that existed** and that the change touched is measured whole for what the
   change made worse: a cyclomatic, cognitive or NPath complexity, nesting depth or
   parameter count higher than that function had. Everything it inherited or improved
   reads 0, and a function the change made no worse is not graded.
5. **Added lines outside every function** (imports, fields, script statements) are
   measured on their own, as top-level code.

**Which function a function was** is decided by the lines it kept, not by its name alone
([FunctionHistory](FunctionHistory.cs)): methods of different types, overloads and anonymous
functions share names, and comparing by name let a complex new `Run` pass because another
type's `Run` was already worse.

1. A function that certainly kept lines of a function of its own name was that function.
   A kept line is certain when its text occurs once in the previous version: it has nowhere
   else to have come from.
2. A function that certainly kept lines only of a function whose name is gone from the file
   is that function renamed, so a rename does not turn inherited complexity into a new
   finding.
3. A function still unplaced was the function of its name it most likely kept lines of, one
   function each, the surest pair first. A kept line right after a placed line, with the
   same text as the previous version's next line, is taken to be that line
   ([LineMap](LineMap.cs)). This tells apart namesakes that kept only a declaration, braces
   and a return that the other also has.
4. A function left over takes the first function of its name nobody has claimed, in file
   order: first the ones that kept some line, then the ones the change wrote every line of.
   This covers a rewrite and a file whose every line changed (re-indented, new line
   endings).
5. Any other function is new.

File order means by line ([LineOwners](LineOwners.cs)). The engine lists a file's functions
most complex first; pairing in that order swapped the histories of two namesakes whose
complexities crossed in one change.

Two cases are decided by rule, because nothing in the text tells them apart. A function
deleted and another of the same name added in one change are compared with each other, which
is lenient. A helper extracted in place (its body lines unchanged, under a new name, with the
original still there) is new and graded whole, like a helper extracted anywhere else.

Lines added inside an existing function are a fragment of it. Measured alone they have
no name, no line and no meaning: until VIBE-274 several such fragments were graded as
one lump of top-level code, and a refactor that split one function into several failed
for it. A caller without line numbers still gets that older behavior (the added lines
measured as text).

This changes **which measurements enter grading**, not the metric formulas. The
standalone `MintLintAnalyzer.AnalyzePath` and `AnalyzeFile` APIs continue to analyze
complete files.

Added-line fragments may have unmatched delimiters. Metric traversal must keep moving
forward through incomplete blocks; in particular, an unclosed `switch`, `match`, or
`select` body must never reset the scan position to its missing closing brace. Source-input
regression tests cover these fragments, including PowerShell `[switch]` parameters.

## Declaration and parameter parsing

C# member signatures stop before field initializers, expression bodies, and generic
constraints. Expression-bodied properties count as fields, while generic methods keep
their declared names even with `where T : new()` constraints. Java annotations with
arguments do not count as methods.

Parameter counts exclude commas inside generic type arguments, including nested lists
whose closing tokens are `>>` or `>>>`. Generic calls in default expressions are also
recognized; comparison operators in defaults preserve parameter separators. These cases
are covered by `Tests/MintLintTests/MintLintParserGapTests.cs`.

A C# type declared inside another type is a type of its own, as is an enum, also when a
`#region`, `#pragma` or `#if` line stands before it. A positional
record's components and a primary constructor's parameters are that type's fields,
nested or not; they are never the parameters of a function. An expression-bodied member
runs to its `;`, so a brace inside the expression (`=> new Row { ... }`,
`=> value is { ... } && ...`) is not its body. Until VIBE-369 a nested
`class Run(A a, B b) { ... }` was a method named `Run` holding the whole type, a nested
nine-component record was a function with nine parameters, and the methods of both
belonged to no function.

## What is and is not code

JavaScript and TypeScript regular expression literals are strings
([RegexContext](Languages/Tokenization/RegexContext.cs)). A `/` divides after a value
and opens a pattern anywhere else. A name, a literal and a closing bracket end a value;
so do a member named like a keyword (`obj.return / 2`), a postfix `++` and TypeScript's
`value!`. A keyword that an expression must follow, such as `return`, does not (`in`,
`new` and `typeof` are left to be values: no pattern follows them in real code, and
they are common words in JSX text), and neither does the parenthesis that
closes an `if`, `while`, `for` or `with` header, so `if (ok) /x/.test(text);` holds a
pattern. A pattern never spans lines or runs past 4,096 characters. Read as code, the
braces and `?` in a pattern moved function boundaries and counted as branches.

JSX is not JavaScript, and the tokenizer does not know where it starts, so three rules
keep its slashes from opening a pattern: a closing brace always ends a value
(`<Tag a={b} />`), `<` and `>` end one too (`</a>`, and the text in
`<a>Terms</a> / <a>Privacy</a>`), and `/>` right after a keyword closes a tag
(`<Route default />`), while `/>Skip</` after a comma is a pattern. A pattern is also
given up when what follows its closing slash cannot follow one: a letter that is not a
flag, or a quote or an angle bracket touching it, as when the slash sits inside an
attribute (`Sign in / <Link to="/signup">`).
Known misreads, all in JSX text with a slash after an operator character, a comma or a
word such as `return`: when a later slash on the line sits inside a quoted attribute
and only flag letters follow it up to a `/`, `.`, `-` or `?`
(`<td>- / <a href="/s?q=add">add</a></td>`), the rest of the file can be read as one
string and no function is reported for it; when the later slash is followed by a space
inside a brace (`<p>Yes, / no {a / b}</p>`), the function ends a line early. Outside
JSX: a pattern that begins with `>` right after `return` or
`case` (`return />x/.test(s)`), read as code; a statement that begins with a pattern
right after a block's closing brace; and a variable that is itself named `await` or
`yield`.

A name written onto a member access is never a keyword: `text.match(...)`,
`promise.catch(...)` and `Symbol.for(...)` are calls, not branches
([KeywordTokens](KeywordTokens.cs)). A dot that stands alone is not an access: after
`docker build -t app .` in a shell script, what follows is still a keyword, while the
`for` of `main.for` is part of a file name. Which
operators reach a member differs by language ([MemberAccess](MemberAccess.cs)): `.`
concatenates in PHP, and `->` is an arrow, not an access, in Java. `match`, `loop` and
`select` are keywords only in
the languages that have them ([LanguageKeywords](LanguageKeywords.cs)); in Python `match`
is one only where a statement starts, a subject follows it and the statement ends in
a colon, also when brackets or a backslash carry it over several lines.

## Cohesion (LCOM4)

`lack_of_cohesion` is the number of groups a type's methods fall into when two methods
are joined by a field both use or by one using the other
([CohesionAnalyzer](CohesionAnalyzer.cs)). One group is a cohesive type.
[MemberUseReader](MemberUseReader.cs) and [BareMemberNames](BareMemberNames.cs) decide
which names in a method are members of its own type.

- A member is named `this.name`, `self.name` or `TypeName.name` everywhere, by its bare
  name in C#, Java and C++, and through the receiver in Go. A use inside a lambda or a
  local function belongs to the method around it, including the expression after a Java
  lambda or switch arrow.
- A qualified name is a member wherever it is declared. A bare name counts when the file
  declares it; in C#, a `_name` and a capitalised `Name(...)` call also count, so a file
  of a partial type and a type that works through its base are not read as unrelated
  methods.
- A parameter hides a member of the same name, and a name that labels something else is
  not a use (`new Row { Name = value }`, `Send(name: value)`, a Java annotation's
  `@Column(name = "x")`). An assignment in an argument list is a use: `Write(count = 1)`.
- A method without a body joins its callers and is never a group of its own. An
  interface measures 0.

The rules read names, not symbols. Where they are wrong they join two methods; they do
not separate methods that share state. Until VIBE-369 only `this.` and `self.` joined
methods, so in C#, Java and Go the measurement was the type's method count.

---

*Last checked: 2026-08-06T18:21:17Z by opencode (glm-5.2)*
