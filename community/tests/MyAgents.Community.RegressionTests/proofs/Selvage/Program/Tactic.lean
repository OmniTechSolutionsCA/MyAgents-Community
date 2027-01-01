import Selvage.Program.Count
import Selvage.Program.Traversal
import Selvage.Program.Invariants
import Selvage.Program.Facts

/-!
# The standard proof about a program (ADR-05)

`sel_program n` proves `Contract.Obligation` for an image. It runs `conditions` and lets the
kernel check that the result is what that function yields. What is left is linear
integer arithmetic for `omega`. For a rule that compares two arrays or lists it guesses a `Loop` from the body and does the same with
`enterLoop` and `aroundLoop`; a body without a loop has to compare them in one call. In any order, it also guesses the loop of every
method that may count, and does the same with `countEnter` and `countAround`.
`sel_outcomes n loops` proves a rule that names exceptions, or whose method has loops with the given
invariants, from `allVC`. `n` bounds the number of instructions on one path. Where `omega` alone does not decide, `sel_ranges` removes the wraps and `sel_facts` adds proven facts about products, quotients and
bits; there is no other strategy, and a statement that is still undecided stays as an open goal.
-/

namespace Selvage.Program
open Lean Meta Elab Tactic

theorem obligation' {c : Contract} {body : Image} {p : Program} {fuel : Nat} {vc : VC} (hload : load body = some p)
    (hvalid : p.valid = true)
    (htypes : (body.method body.entry).any (fun m => m.params == c.params && m.returns == c.returns) = true)
    (hvc : conditions c p fuel = vc) (h : ∀ E, vc.holds E) : c.Obligation body :=
  obligation p fuel hload hvalid htypes fun _ _ _ => hvc ▸ h _

section
variable (E : Env)
theorem int_lit (n : Int) : E.int (.lit n) = n := by simp only [Env.int]
theorem int_add (a b : Term) : E.int (.add a b) = E.int a + E.int b := by simp only [Env.int]
theorem int_sub (a b : Term) : E.int (.sub a b) = E.int a - E.int b := by simp only [Env.int]
theorem int_mul (a b : Term) : E.int (.mul a b) = E.int a * E.int b := by simp only [Env.int]
theorem int_div (a : Term) (k : Int) : E.int (.div a k) = E.int a / k := by simp only [Env.int]
theorem int_mod (a : Term) (k : Int) : E.int (.mod a k) = E.int a % k := by simp only [Env.int]
theorem int_quot (a b : Term) : E.int (.quot a b) = (E.int a).tdiv (E.int b) := by simp only [Env.int]
theorem int_band (a b : Term) : E.int (.band a b) = bitAnd (E.int a) (E.int b) := by simp only [Env.int]
theorem int_wrap32 (a : Term) : E.int (.wrap32 a) = (E.int a + 2147483648) % 4294967296 - 2147483648 := by simp only [Env.int]
theorem int_wrap64 (a : Term) : E.int (.wrap64 a) = (E.int a + 9223372036854775808) % 18446744073709551616 - 9223372036854775808 := by
  simp only [Env.int]
theorem int_uns32 (a : Term) : E.int (.uns32 a) = E.int a % 4294967296 := by simp only [Env.int]
theorem int_uns64 (a : Term) : E.int (.uns64 a) = E.int a % 18446744073709551616 := by simp only [Env.int]
open Classical in
theorem int_flag (p : Term) : E.int (.flag p) = if E.prop p then 1 else 0 := by simp only [Env.int]
open Classical in
theorem int_ite (p a b : Term) : E.int (.ite p a b) = if E.prop p then E.int a else E.int b := by simp only [Env.int]
end

/-- What is left of `Env.int` after unfolding is an unknown: an argument, a field, an address, or a place that does not exist
    and whose value does not matter. -/
private def isAtom (e : Lean.Expr) : Bool := e.isAppOfArity ``Env.int 2

/-- Replaces every unknown by a variable, so that `omega` compares names and not terms. -/
elab "sel_unknowns" : tactic => withMainContext do
  let goal ← getMainGoal
  let target ← instantiateMVars (← goal.getType)
  let mut atoms : Array Lean.Expr := #[]
  let mut seen : ExprSet := {}
  let found ← IO.mkRef (#[] : Array Lean.Expr)
  let _ ← Meta.transform target (pre := fun e => do
    if isAtom e then found.modify (·.push e); return .done e else return .continue)
  for e in ← found.get do
    unless seen.contains e do
      seen := seen.insert e
      atoms := atoms.push e
  let (_, goal) ← goal.generalize (atoms.map fun e => { expr := e, xName? := some `x })
  replaceMainGoal [goal]

/-! ## Conditions for every position

The body of a `VC.all` speaks about another position than the rest, so it becomes a goal of its own. -/

def VC.rest : VC → VC
  | .need p v => .need p v.rest
  | .assume p v => .assume p v.rest
  | .fork p a b => .fork p a.rest b.rest
  | .all _ v => v.rest
  | v => v

def VC.bodies : VC → List VC
  | .need _ v | .assume _ v => v.bodies
  | .fork _ a b => a.bodies ++ b.bodies
  | .all b v => b :: v.bodies
  | _ => []

def AllHold (vs : List VC) : Prop := ∀ v ∈ vs, ∀ E, v.holds E

theorem AllHold.nil : AllHold [] := fun _ h => by cases h
theorem AllHold.cons {v : VC} {vs : List VC} (h : ∀ E, v.holds E) (hs : AllHold vs) : AllHold (v :: vs) := fun u hu =>
  (List.mem_cons.mp hu).elim (fun e => e ▸ h) (hs u)

theorem holds_of_parts : ∀ {v : VC}, (∀ E, v.rest.holds E) → AllHold v.bodies → ∀ E, v.holds E := by
  have key : ∀ (v : VC) (E : Env), v.rest.holds E → AllHold v.bodies → v.holds E := by
    intro v
    induction v with
    | done => intro E h _; exact h
    | fail => intro E h _; exact h
    | need p v ih => intro E h hb; exact ⟨h.1, fun hp => ih E (h.2 hp) hb⟩
    | assume p v ih => intro E h hb hp; exact ih E (h hp) hb
    | fork p a b iha ihb =>
      intro E h hb
      exact ⟨fun hp => iha E (h.1 hp) fun v hv => hb v (List.mem_append_left _ hv), fun hp => ihb E (h.2 hp) fun v hv => hb v (List.mem_append_right _ hv)⟩
    | all b v _ ih =>
      intro E h hb
      exact ⟨fun i junk => hb b (List.mem_cons_self ..) _, ih E h fun u hu => hb u (List.mem_cons_of_mem _ hu)⟩
  intro v h hb E
  exact key v E (h E) hb

/-! ## The loop of a body

What stands here is a guess and proves nothing: `loop_sound` asks for the conditions of whatever `Loop` comes out. The slots at an
arrival are not visible from outside a `VC`, so the runs below write them into the goal of the arrival. -/

private def packSlot : SVal → Term
  | .i32 t => .eq t .tt
  | .i64 t => .lt t .tt
  | .null => .tt
  | .loc l => .not (.addr l)
  | _ => .ff

private def pack (g : SFrame) (w : SWorld) : VC :=
  let list (ts : List Term) := ts.foldr Term.and .tt
  .done (.and (list (g.args.map packSlot)) (.and (list (g.locals.map packSlot)) (list (w.path.map fun e => if e.2 then e.1 else .not e.1))))

private def unpackList : Term → List Term
  | .and a b => a :: unpackList b
  | _ => []

/-- The number of a slot whose value is not known. -/
private def unpackSlot (n : Nat) : Term → SVal
  | .eq t .tt => .i32 t
  | .lt t .tt => .i64 t
  | .tt => .null
  | .not (.addr l) => .loc l
  | _ => .junk n

private def unpack : Term → Option (List SVal × List SVal × List Term)
  | .and a (.and l f) =>
    let args := (unpackList a).mapIdx unpackSlot
    some (args, (unpackList l).mapIdx fun i t => unpackSlot (args.length + i) t, unpackList f)
  | _ => none

private partial def arrivals : VC → List (List SVal × List SVal × List Term)
  | .done t => (unpack t).toList
  | .fail => []
  | .need _ r | .assume _ r | .all _ r => arrivals r
  | .fork _ a b => arrivals a ++ arrivals b

private def targets : Instr → List Nat
  | .core (.br t) | .core (.brfalse t) | .core (.brtrue t) | .core (.bcmp _ t) | .bcmpUn _ t => [t]
  | .switch ts => ts
  | _ => []

/-- Where a loop may begin: the targets of jumps into the range of a backward jump, first those from outside. -/
private def heads (code : List (Nat × Instr × Nat)) : List Nat :=
  let jumps := code.flatMap fun (pc, i, _) => (targets i).map (pc, ·)
  let back := jumps.filter fun (pc, t) => t ≤ pc
  (back.flatMap fun (last, first) => (jumps.filter fun (pc, t) => (pc < first || last < pc) && first ≤ t && t ≤ last).map (·.2) ++ [first]).eraseDups

/-- Whether something is added to the value. How much is for `omega`. -/
private def grows (v : Term) : SVal → Bool
  | .i32 (.wrap32 (.add a b)) | .i32 (.add a b) => a = v ∨ b = v
  | _ => false

private def isNext : SVal → Bool
  | .i32 (.wrap32 (.add .index (.lit 1))) | .i32 (.add .index (.lit 1)) => true
  | _ => false

/-- What an arrival at the position `next` leaves of a slot. -/
private def settle (n : Nat) (want got : SVal) : SVal :=
  match want with
  | .i32 .index => if got = want then .i32 (.lit 0) else if isNext got then want else .junk n
  | .i32 .tally => if got = want ∨ grows .tally got then want else .junk n
  | .junk _ => want
  | _ => if want = got ∧ want.fixed then want else .junk n

private def settleAll (offset : Nat) (wants gots : List SVal) : List SVal :=
  (wants.zip gots).mapIdx fun i (w, g) => settle (offset + i) w g

/-- Runs one pass until the slots no longer change. Every round changes a slot, and no slot changes more than twice. -/
private def settled (run : Loop → List (List SVal × List SVal × List Term)) : Nat → Loop → Loop
  | 0, L => L
  | n + 1, L =>
    let next := (run L).foldl (fun L (a, l, _) => { L with args := settleAll 0 L.args a, locals := settleAll L.args.length L.locals l }) L
    if next.args = L.args ∧ next.locals = L.locals then L else settled run n next

/-- What a run to a loop and one pass of it leave, for a guess of the slots. -/
private structure Search where
  head : Nat
  first : List (List SVal × List SVal × List Term)
  pass : Loop → List (List SVal × List SVal × List Term)

private def Search.guess (q : Search) (adjust : Loop → Loop) : Option Loop := do
  let (a, l, facts) :: more := q.first | none
  -- A slot that holds zero may count. Whatever depends on the way to the loop is not known.
  let count := fun v => if v = .i32 (.lit 0) then .i32 .index else v
  let agree := fun (offset : Nat) (vs : List SVal) (others : List (List SVal)) => vs.mapIdx fun i v =>
    if v.fixed ∧ others.all (·[i]? = some v) then count v else .junk (offset + i)
  let L : Loop := {
    head := q.head
    args := agree 0 a (more.map (·.1))
    locals := agree a.length l (more.map (·.2.1))
    facts := facts.filter fun t => t.fixed && more.all (·.2.2.contains t) }
  return settled q.pass (2 * (a.length + l.length)) (adjust L)

/-- The loop of the entry. A body without one gets a `Loop` that nothing reaches. -/
def guessLoop (c : Contract) (p : Program) (fuel : Nat) (counters : List Nat) : Option Loop := do
  let (args, _) ← start c.params 0
  let m ← p.image.method p.image.entry
  let code ← assoc p.codes p.image.entry
  let [it] := c.items | none
  let (a, b) ← it.params c.params args
  let rule := some ⟨it, a, b, counters⟩
  let heads := heads code.instrs
  if heads.isEmpty then return { loops := false, head := code.instrs.foldl (fun n (pc, _, _) => max n (pc + 1)) 0, args := [], locals := [], facts := [] }
  heads.findSome? fun head => Search.guess {
    head
    first := arrivals (enterVC p p.image.entry args fun f => runToVC c.params p head fuel f ⟨[], [], [], [], [], rule⟩ pack fun _ _ => .fail)
    pass := fun L => arrivals (runToVC c.params p head fuel ⟨m, code, L.args, L.locals, [], head⟩
      ⟨[], [], [], learnAll [] L.facts, [], rule⟩ pack fun _ _ => .fail) } id

/-- Of the slots that hold zero at first, one that grows by 1 in every pass is the position, and any other one that grows is the
    number found so far. -/
private def tallies (pass : Loop → List (List SVal × List SVal × List Term)) (L : Loop) : Loop :=
  let ends := pass L
  let slot := fun (gots : List (List SVal)) (i : Nat) (v : SVal) =>
    let gots := gots.filterMap (·[i]?)
    if v = .i32 .index ∧ gots.any (grows .index) ∧ gots.all (fun g => g = v ∨ grows .index g) ∧ !gots.all isNext then .i32 .tally else v
  { L with args := L.args.mapIdx (slot (ends.map (·.1))), locals := L.locals.mapIdx (slot (ends.map (·.2.1))) }

/-- The loop of a method that takes an array or a list and a value and returns a number. -/
def guessCount (p : Program) (fuel t : Nat) : Option Loop := do
  let m ← p.image.method t
  let [.items _ _, _] := m.params | none
  let some .int32 := m.returns | none
  let code ← assoc p.codes t
  let (args, _) ← start m.params 0
  (heads code.instrs).findSome? fun head =>
    let pass := fun (L : Loop) => arrivals (runToVC m.params p head fuel ⟨m, code, L.args, L.locals, [], head⟩
      ⟨[], [], [], learnAll [] L.facts, [], none⟩ pack fun _ _ => .fail)
    Search.guess {
      head
      first := arrivals (enterVC p t args fun f => runToVC m.params p head fuel f ⟨[], [], [], [(isNull (.arg 0), false)], [], none⟩ pack fun _ _ => .fail)
      pass } (tallies pass)

/-- The methods that may count, each with its loop. -/
def guessCounts (p : Program) (fuel : Nat) : List (Nat × Loop) :=
  p.image.methods.filterMap fun m => if m.token = p.image.entry then none else (guessCount p fuel m.token).map (m.token, ·)

/-! ## Reading a rule

`conditions` runs in the tactic, so the contract and the image have to be there as values. They are read out of
their terms constructor by constructor. A mistake here cannot prove anything: the kernel evaluates
`conditions` on the terms themselves and compares. -/

/-- A term in normal form: a number, or a constructor with its fields. -/
inductive Data where
  | nat (n : Nat)
  | node (name : Name) (fields : List Data)

partial def readData (e : Lean.Expr) : MetaM Data := do
  let e ← ofExceptKernelException (Kernel.whnf (← getEnv) (← getLCtx) e)
  if let .lit (.natVal n) := e then return .nat n
  let some name := e.getAppFn.constName? | throwError "not a closed term: {e}"
  let .ctorInfo info ← getConstInfo name | throwError "not a constructor: {e}"
  let fields := e.getAppArgs.toList.drop info.numParams
  match name, fields with
  | ``Nat.zero, _ => return .nat 0
  | ``Nat.succ, [n] => match ← readData n with
    | .nat n => return .nat (n + 1)
    | _ => throwError "not a number: {e}"
  | ``BitVec.ofFin, [n] => readData n
  | ``Fin.mk, n :: _ => readData n
  | _, _ => return .node name (← fields.mapM readData)

class FromData (α : Type) where
  get : Data → Option α
export FromData (get)

instance : FromData Nat := ⟨fun | .nat n => some n | _ => none⟩
instance {n : Nat} : FromData (BitVec n) := ⟨fun | .nat b => some (BitVec.ofNat n b) | _ => none⟩
instance : FromData Bool := ⟨fun | .node ``Bool.true _ => some true | .node ``Bool.false _ => some false | _ => none⟩
instance {α : Type} [FromData α] : FromData (Option α) := ⟨fun
  | .node ``Option.none _ => some none
  | .node ``Option.some [v] => (get v).map some
  | _ => none⟩
instance {α β : Type} [FromData α] [FromData β] : FromData (α × β) := ⟨fun
  | .node ``Prod.mk [a, b] => return (← get a, ← get b)
  | _ => none⟩
partial def getList {α : Type} [FromData α] : Data → Option (List α)
  | .node ``List.nil _ => some []
  | .node ``List.cons [v, vs] => return (← get v) :: (← getList vs)
  | _ => none
instance {α : Type} [FromData α] : FromData (List α) := ⟨getList⟩

instance : FromData NumTy := ⟨fun
  | .node n _ => [(``NumTy.i8, NumTy.i8), (``NumTy.u8, .u8), (``NumTy.i16, .i16), (``NumTy.u16, .u16), (``NumTy.i32, .i32), (``NumTy.u32, .u32),
      (``NumTy.i64, .i64), (``NumTy.u64, .u64)].lookup n
  | _ => none⟩
partial def getKind : Data → Option Kind
  | .node ``Kind.num [t] => (get t).map .num
  | .node ``Kind.bool _ => some .bool
  | .node ``Kind.int32 _ => some .int32
  | .node ``Kind.int64 _ => some .int64
  | .node ``Kind.ref [c] => (get c).map .ref
  | .node ``Kind.items [l, k] => return .items (← get l) (← getKind k)
  | .node ``Kind.other _ => some .other
  | _ => none
instance : FromData Kind := ⟨getKind⟩
instance : FromData Field := ⟨fun
  | .node ``Field.mk [t, o, k] => return ⟨← get t, ← get o, ← get k⟩
  | _ => none⟩
instance : FromData Class := ⟨fun
  | .node ``Class.mk [t, b, s] => return ⟨← get t, ← get b, ← get s⟩
  | _ => none⟩
instance : FromData Method := ⟨fun
  | .node ``Method.mk [t, o, s, v, p, r, lt, l, b] =>
    return ⟨← get t, ← get o, ← get s, ← get v, ← get p, ← get r, ← get lt, ← get l, ← get b⟩
  | _ => none⟩
instance : FromData Exn := ⟨fun
  | .node n _ => [(``Exn.overflow, Exn.overflow), (``Exn.nullReference, .nullReference), (``Exn.divideByZero, .divideByZero),
      (``Exn.argument, .argument), (``Exn.argumentNull, .argumentNull), (``Exn.argumentOutOfRange, .argumentOutOfRange),
      (``Exn.invalidOperation, .invalidOperation), (``Exn.notSupported, .notSupported), (``Exn.notImplemented, .notImplemented),
      (``Exn.arithmetic, .arithmetic), (``Exn.format, .format), (``Exn.indexOutOfRange, .indexOutOfRange), (``Exn.other, .other)].lookup n
  | _ => none⟩
instance : FromData External := ⟨fun
  | .node ``External.objectInit _ => some .objectInit
  | .node ``External.delegateNew _ => some .delegateNew
  | .node ``External.delegateInvoke [p, r] => return .delegateInvoke (← get p) (← get r)
  | .node ``External.exception [e, n] => return .exception (← get e) (← get n)
  | .node ``External.listCount _ => some .listCount
  | .node ``External.listItem [k] => return .listItem (← get k)
  | .node ``External.comparerNew _ => some .comparerNew
  | .node ``External.reverseInts _ => some .reverseInts
  | .node ``External.iteratorEqual _ => some .iteratorEqual
  | .node ``External.sequenceEqual _ => some .sequenceEqual
  | .node ``External.monitorEnter _ => some .monitorEnter
  | .node ``External.monitorExit _ => some .monitorExit
  | .node ``External.opaque [p, r] => return .opaque (← get p) (← get r)
  | _ => none⟩
instance : FromData Static := ⟨fun
  | .node ``Static.cache [m, b] => return .cache (← get m) (← get b)
  | .node ``Static.instance [c] => return .instance (← get c)
  | _ => none⟩
instance : FromData Image := ⟨fun
  | .node ``Image.mk [e, m, x, f, c, o, s, a, t, v, h] => return ⟨← get e, ← get m, ← get x, ← get f, ← get c, ← get o, ← get s, ← get a, ← get t, ← get v, ← get h⟩
  | _ => none⟩

instance : FromData Ty := ⟨fun
  | .node ``Ty.bool _ => some .bool
  | .node ``Ty.int32 _ => some .int32
  | .node ``Ty.int64 _ => some .int64
  | .node ``Ty.uint32 _ => some .uint32
  | .node ``Ty.uint64 _ => some .uint64
  | _ => none⟩
instance : FromData Val := ⟨fun
  | .node ``Val.bool [b] => (get b).map .bool
  | .node ``Val.int32 [b] => (get b).map .int32
  | .node ``Val.int64 [b] => (get b).map .int64
  | .node ``Val.uint32 [b] => (get b).map .uint32
  | .node ``Val.uint64 [b] => (get b).map .uint64
  | _ => none⟩
instance : FromData Op1 := ⟨fun
  | .node ``Op1.not _ => some .not
  | .node ``Op1.neg _ => some .neg
  | _ => none⟩
instance : FromData Op2 := ⟨fun
  | .node n _ => [(``Op2.add, Op2.add), (``Op2.sub, .sub), (``Op2.mul, .mul), (``Op2.div, .div), (``Op2.rem, .rem), (``Op2.bitAnd, .bitAnd),
      (``Op2.bitOr, .bitOr), (``Op2.bitXor, .bitXor), (``Op2.eq, .eq), (``Op2.ne, .ne), (``Op2.lt, .lt), (``Op2.le, .le),
      (``Op2.gt, .gt), (``Op2.ge, .ge), (``Op2.and, .and), (``Op2.or, .or)].lookup n
  | _ => none⟩
partial def getExpr : Data → Option Selvage.Expr
  | .node ``Selvage.Expr.const [v] => return .const (← get v)
  | .node ``Selvage.Expr.param [i, t] => return .param (← get i) (← get t)
  | .node ``Selvage.Expr.result [t] => return .result (← get t)
  | .node ``Selvage.Expr.unary [o, c, a] => return .unary (← get o) (← get c) (← getExpr a)
  | .node ``Selvage.Expr.binary [o, c, a, b] => return .binary (← get o) (← get c) (← getExpr a) (← getExpr b)
  | .node ``Selvage.Expr.cond [c, a, b] => return .cond (← getExpr c) (← getExpr a) (← getExpr b)
  | .node ``Selvage.Expr.widen [a] => return .widen (← getExpr a)
  | .node ``Selvage.Expr.widenUn [a] => return .widenUn (← getExpr a)
  | _ => none
instance : FromData Selvage.Expr := ⟨getExpr⟩
instance : FromData Root := ⟨fun
  | .node ``Root.arg [i] => (get i).map .arg
  | .node ``Root.result _ => some .result
  | _ => none⟩
instance : FromData Place := ⟨fun
  | .node ``Place.mk [r, f, o] => return ⟨← get r, ← get f, ← get o⟩
  | _ => none⟩
instance : FromData Observation := ⟨fun
  | .node ``Observation.value [p, t] => return .value (← get p) (← get t)
  | .node ``Observation.isNull [p] => return .isNull (← get p)
  | .node ``Observation.same [p, q] => return .same (← get p) (← get q)
  | _ => none⟩
instance : FromData Items := ⟨fun
  | .node ``Items.mk [l, r, o, s, a] => return ⟨← get l, ← get r, ← get o, ← get s, ← get a⟩
  | _ => none⟩
instance : FromData Contract := ⟨fun
  | .node ``Contract.mk [p, r, o, i, q, e] => return ⟨← get p, ← get r, ← get o, ← get i, ← get q, ← get e⟩
  | _ => none⟩

def readValue {α : Type} [FromData α] (e : Lean.Expr) : MetaM α := do
  match get (← readData e) with
  | some v => return v
  | none => throwError "unexpected term: {e}"

instance {n : Nat} : ToExpr (BitVec n) where
  toExpr b := mkApp2 (mkConst ``BitVec.ofNat) (toExpr n) (toExpr b.toNat)
  toTypeExpr := mkApp (mkConst ``BitVec) (toExpr n)

deriving instance ToExpr for Cil.BinOp
deriving instance ToExpr for Cil.Cond
deriving instance ToExpr for Cil.Instr
deriving instance ToExpr for NumTy
deriving instance ToExpr for NumOp
deriving instance ToExpr for Shift
deriving instance ToExpr for Kind
deriving instance ToExpr for UCond
deriving instance ToExpr for Exn
deriving instance ToExpr for Region
deriving instance ToExpr for Pending
deriving instance ToExpr for Address
deriving instance ToExpr for Instr
deriving instance ToExpr for Field
deriving instance ToExpr for Class
deriving instance ToExpr for Method
deriving instance ToExpr for External
deriving instance ToExpr for Static
deriving instance ToExpr for Image
deriving instance ToExpr for Code
deriving instance ToExpr for Program
deriving instance ToExpr for SVal
deriving instance ToExpr for Loop

/-- `rfl` for a closed equation, left to the kernel. -/
def byKernel (statement value : Lean.Expr) : MetaM Lean.Expr := do
  mkExpectedTypeHint (← mkEqRefl value) statement

theorem holds_of_eq {a b : VC} (h : a = b) (hb : ∀ E, b.holds E) : ∀ E, a.holds E := h ▸ hb
theorem holds_of_eqs {a r : VC} {bs : List VC} (h1 : a.rest = r) (h2 : a.bodies = bs) (hr : ∀ E, r.holds E) (hb : AllHold bs) : ∀ E, a.holds E :=
  holds_of_parts (h1 ▸ hr) (h2 ▸ hb)

/-- A goal `∀ E, vc.holds E`. -/
private def holdsGoal (vc : Lean.Expr) : MetaM Lean.Expr := do
  mkFreshExprMVar (← withLocalDeclD `E (mkConst ``Env) fun E => do mkForallFVars #[E] (← mkAppM ``VC.holds #[vc, E]))

/-- A proof of `∀ E, conds.holds E` for conditions with this value, and what is left to show for it. -/
private def withConditions (conds : Lean.Expr) (value : VC) : MetaM (Lean.Expr × List MVarId) := do
  if value.bodies.isEmpty then
    let vc := toExpr value
    let goal ← holdsGoal vc
    return (← mkAppM ``holds_of_eq #[← byKernel (← mkEq conds vc) vc, goal], [goal.mvarId!])
  let rest := toExpr value.rest
  let bodies := toExpr value.bodies
  let first ← holdsGoal rest
  let mut proof := mkConst ``AllHold.nil
  let mut goals := []
  for b in value.bodies.reverse do
    let goal ← holdsGoal (toExpr b)
    proof ← mkAppM ``AllHold.cons #[goal, proof]
    goals := goal.mvarId! :: goals
  let h1 ← byKernel (← mkEq (← mkAppM ``VC.rest #[conds]) rest) rest
  let h2 ← byKernel (← mkEq (← mkAppM ``VC.bodies #[conds]) bodies) bodies
  return (← mkAppM ``holds_of_eqs #[h1, h2, first, proof], first.mvarId! :: goals)

elab "sel_conditions " fuel:num : tactic => withMainContext do
  let goal ← getMainGoal
  let target ← whnfR (← instantiateMVars (← goal.getType))
  let some (contract, body) := target.app2? ``Contract.Obligation | throwError "not a rule about a program"
  let rule : Contract ← readValue contract
  let image : Image ← readValue body
  let some decoded := load image | throwError "the body does not decode"
  let loaded ← mkAppM ``load #[body]
  let program := toExpr decoded
  let steps := mkRawNatLit fuel.getNat
  let hload ← byKernel (← mkEq loaded (← mkAppM ``Option.some #[program])) (← mkAppM ``Option.some #[program])
  if let some (e, _) := image.externals.find? (·.2 == .iteratorEqual) then
    let some (r, _) := image.externals.find? (·.2 == .reverseInts)
      | throwError "finite traversal requires two Reverse<int> calls on int arrays"
    unless ← isDefEq contract (mkConst ``Traversal.rule) do
      throwError "finite traversal requires two non-null int arrays and ordered SameValues"
    let proof ← mkAppOptM ``Traversal.verified #[body, program, toExpr r, toExpr e, hload]
    let (args, _, _) ← forallMetaTelescope (← inferType proof)
    goal.assign (mkAppN proof args)
    replaceMainGoal (args.toList.map (·.mvarId!))
  else if rule.items.isEmpty then
    let conds ← mkAppM ``conditions #[contract, program, steps]
    let vc := toExpr (conditions rule decoded fuel.getNat)
    let hvc ← byKernel (← mkEq conds vc) vc
    let proof ← mkAppOptM ``obligation' #[contract, body, program, steps, vc, hload]
    let (args, _, _) ← forallMetaTelescope (← inferType proof)
    let [valid, types, conditions, rest] := args.toList | throwError "unexpected statement"
    conditions.mvarId!.assign hvc
    goal.assign (mkAppN proof args)
    replaceMainGoal [valid.mvarId!, types.mvarId!, rest.mvarId!]
  else
    let [it] := rule.items | throwError "the rule compares more than one pair"
    let items ← mkAppM ``Contract.items #[contract]
    let list ← ofExceptKernelException (Kernel.whnf (← getEnv) (← getLCtx) items)
    let some (_, item, _) := list.app3? ``List.cons | throwError "unexpected term: {list}"
    let single ← mkListLit (← inferType item) [item]
    let hitems ← byKernel (← mkEq items single) single
    let counts := if it.anyOrder then guessCounts decoded fuel.getNat else []
    let counters := counts.map (·.1)
    let some guess := guessLoop rule decoded fuel.getNat counters | throwError "the body has no loop the proof can follow"
    let mut goals := []
    let mut counted ← mkAppOptM ``AllCounted.nil #[item, program, steps]
    for (t, L) in counts.reverse do
      let token := toExpr t
      let loop := toExpr L
      let (enter, first) ← withConditions (← mkAppM ``countEnter #[program, steps, token, loop]) (countEnter decoded fuel.getNat t L)
      let (around, second) ← withConditions (← mkAppM ``countAround #[item, program, steps, token, loop]) (countAround it decoded fuel.getNat t L)
      counted ← mkAppM ``AllCounted.cons #[loop, enter, around, counted]
      goals := first ++ second ++ goals
    let loop := toExpr guess
    let tokens := toExpr counters
    let (enter, first) ← withConditions (← mkAppM ``enterLoop #[contract, program, steps, tokens, loop]) (enterLoop rule decoded fuel.getNat counters guess)
    let yes := toExpr true
    let loops ← mkEq (← mkAppM ``Loop.loops #[loop]) yes
    let (around, second) ← if guess.loops then do
        let (around, second) ← withConditions (← mkAppM ``aroundLoop #[contract, program, steps, tokens, loop]) (aroundLoop rule decoded fuel.getNat counters guess)
        pure (← withLocalDeclD `h loops fun h => mkLambdaFVars #[h] around, second)
      else
        let goal ← mkFreshExprMVar (← mkArrow loops (← withLocalDeclD `E (mkConst ``Env) fun E => do
          mkForallFVars #[E] (← mkAppM ``VC.holds #[← mkAppM ``aroundLoop #[contract, program, steps, tokens, loop], E])))
        let [] ← goal.mvarId!.intro1 >>= fun (h, g) => g.cases h <&> (·.toList) | throwError "unexpected loop"
        pure (goal, [])
    let proof ← mkAppOptM ``loop_obligation' #[contract, body, item, program, steps, tokens, loop, hitems, hload]
    let (args, _, _) ← forallMetaTelescope (← inferType proof)
    let [valid, types, counts, enters, passes] := args.toList | throwError "unexpected statement"
    counts.mvarId!.assign counted
    enters.mvarId!.assign enter
    passes.mvarId!.assign around
    goal.assign (mkAppN proof args)
    replaceMainGoal ([valid.mvarId!, types.mvarId!] ++ goals ++ first ++ second)

/-- One path after the other. -/
macro "sel_paths" : tactic => `(tactic|
  repeat' first
    | intro _
    | apply And.intro)

/-! An arithmetic result that the path keeps in range does not wrap around. `omega` splits every remainder into cases, so a chain of them
takes it long; these facts remove them one by one. -/
theorem fits32 {a : Int} (h : -2147483648 ≤ a) (h' : a < 2147483648) : (a + 2147483648) % 4294967296 - 2147483648 = a := by omega
theorem fits64 {a : Int} (h : -9223372036854775808 ≤ a) (h' : a < 9223372036854775808) :
    (a + 9223372036854775808) % 18446744073709551616 - 9223372036854775808 = a := by omega
theorem below {a k : Int} (h : 0 ≤ a) (h' : a < k) : a % k = a := Int.emod_eq_of_lt h h'
theorem chosen {c : Prop} [Decidable c] {a b : Int} (h : c) : (if c then a else b) = a := ite_eq_left h
theorem other {c : Prop} [Decidable c] {a b : Int} (h : ¬ c) : (if c then a else b) = b := ite_eq_right h

/-- Removes what does not wrap around on this path, and choices that are decided. -/
macro "sel_ranges" place:(Parser.Tactic.location)? : tactic => `(tactic| simp (disch := omega) only [↓fits32, ↓fits64, below, chosen, other] $[$place]?)

/-! ## Exceptions as a result, and loops with an invariant -/

instance : FromData Invariant := ⟨fun
  | .node ``Invariant.mk [h, o, i, m] => return ⟨← get h, ← get o, ← get i, ← get m⟩
  | _ => none⟩

theorem all_of_eq {a b : List VC} (h : a = b) (hb : AllHold b) : ∀ vc ∈ a, ∀ E, vc.holds E := by subst h; exact hb

/-- `sel_outcome_conditions fuel loops` for a rule that names exceptions, or whose method has loops with an invariant. One goal is left for
    the way to the first loop and one for each loop. -/
elab "sel_outcome_conditions " fuel:num ppSpace loops:term:max : tactic => withMainContext do
  let goal ← getMainGoal
  let target ← whnfR (← instantiateMVars (← goal.getType))
  let listed ← elabTermEnsuringType loops (some (← mkAppM ``List #[mkConst ``Invariant]))
  let (contract, asked, body, name) ← match target.getAppFnArgs with
    | (``Contract.Throwing, #[c, a, b]) => pure (c, some a, b, ``throwing)
    | (``Contract.Obligation, #[c, b]) => pure (c, none, b, ``looping)
    | _ => throwError "not a rule about a program"
  let rule : Contract ← readValue contract
  let exceptions : Asked ← match asked with
    | some a => readValue a
    | none => pure []
  let cuts : List Invariant ← readValue listed
  let image : Image ← readValue body
  let some decoded := load image | throwError "the body does not decode"
  let loaded ← mkAppM ``load #[body]
  let program := toExpr decoded
  let steps := mkRawNatLit fuel.getNat
  let hload ← byKernel (← mkEq loaded (← mkAppM ``Option.some #[program])) (← mkAppM ``Option.some #[program])
  let askedTerm ← match asked with
    | some a => pure a
    | none => mkAppOptM ``List.nil #[← mkAppM ``Prod #[mkConst ``Exn, mkConst ``Selvage.Expr]]
  let conds ← mkAppM ``allVC #[contract, askedTerm, listed, program, steps]
  let found := allVC rule exceptions cuts decoded fuel.getNat
  let vcs := toExpr found
  let hvc ← byKernel (← mkEq conds vcs) vcs
  let mut goals := []
  let mut proof := mkConst ``AllHold.nil
  for vc in found.reverse do
    let holds ← withLocalDeclD `E (mkConst ``Env) fun E => do mkForallFVars #[E] (← mkAppM ``VC.holds #[toExpr vc, E])
    let left ← mkFreshExprSyntheticOpaqueMVar holds
    goals := left.mvarId! :: goals
    proof ← mkAppM ``AllHold.cons #[left, proof]
  let all ← mkAppM ``all_of_eq #[hvc, proof]
  let given := if asked.isSome then #[contract, askedTerm, listed, body, program, steps, hload] else #[contract, listed, body, program, steps, hload]
  let whole ← mkAppOptM name (given.map some)
  let (args, _, _) ← forallMetaTelescope (← inferType whole)
  let [valid, types, rest] := args.toList | throwError "unexpected statement"
  rest.mvarId!.assign all
  goal.assign (mkAppN whole args)
  replaceMainGoal (valid.mvarId! :: types.mvarId! :: goals)


/-- The conditions as statements about unknown integers, one goal per path. -/
macro "sel_split" : tactic => `(tactic| (
  simp only [VC.holds, Env.prop, int_lit, int_add, int_sub, int_mul, int_div, int_mod, int_quot, int_band, int_wrap32, int_wrap64, int_uns32, int_uns64, int_flag, int_ite,
    true_iff, iff_true, false_iff, iff_false, not_true_eq_false, not_false_eq_true, true_and, and_true, false_and, and_false,
    true_or, or_true, false_or, or_false, true_implies, false_implies, implies_true, ite_true, ite_false]
  try sel_unknowns
  sel_paths))

/-- Fewer comparisons than this in one goal are left to `omega` together. -/
private def manyComparisons := 6

/-- Decides the comparisons of a goal one by one, by what the path says, and removes the choices they stand in. `omega` alone would go
    through the combinations of them. Fails if there are only a few or none can be decided. -/
elab "sel_decided" : tactic => withMainContext do
  let goal ← getMainGoal
  let target ← instantiateMVars (← goal.getType)
  let found ← IO.mkRef (#[] : Array Lean.Expr)
  target.forEach fun e => do
    let compares := match e.getAppFnArgs with
      | (``Eq, #[.const ``Int _, _, _]) | (``LE.le, #[.const ``Int _, _, _, _]) | (``LT.lt, #[.const ``Int _, _, _, _]) => true
      | _ => false
    if compares && !e.hasLooseBVars && (e.find? (·.isConstOf ``ite)).isNone then
      found.modify fun all => if all.contains e then all else all.push e
  let comparisons ← found.get
  if comparisons.size < manyComparisons then throwError "only a few comparisons"
  let mut facts : SimpTheorems := {}
  for law in [``ite_true, ``ite_false, ``true_and, ``and_true, ``false_and, ``and_false, ``true_or, ``or_true, ``false_or, ``or_false,
      ``not_true_eq_false, ``not_false_eq_true, ``eq_self] do
    facts ← facts.addConst law
  let mut decided := 0
  for c in comparisons do
    if let some proof := ← do match ← byOmega (mkNot c) with
        | some no => pure (some no)
        | none => byOmega c then
      facts ← facts.add (.other (.num `decided decided)) #[] proof
      decided := decided + 1
  if decided = 0 then throwError "nothing is decided"
  let context ← Simp.mkContext (simpTheorems := #[facts]) (congrTheorems := ← getSimpCongrTheorems)
  let (left, _) ← simpTarget goal context
  replaceMainGoal left.toList

/-- One path, by what is known about its products, quotients and common digits. -/
macro "sel_by_facts" : tactic => `(tactic| (
  apply Classical.byContradiction
  intro _
  sel_facts
  first
    | omega
    -- A second round: what simplified the operands of a quotient lets the quotient itself be simplified.
    | (sel_quotients
       try sel_ranges at *
       try sel_ranges at *
       all_goals (
         sel_facts
         omega))))

/-- More choices than this are not taken apart: each one doubles the paths. -/
private def mostChoices := 4

/-- Takes the choices apart that stand in a product, a quotient or common digits and that the path does not decide. `omega` splits the
    others itself, but these terms are names for it. Fails if there is none. -/
elab "sel_choices" : tactic => do
  let rec go : Nat → TacticM Unit
    | 0 => withMainContext do
      if (← openChoice).isSome then throwError "too many choices"
    | left + 1 => withMainContext do
      let some c ← openChoice | return
      let c ← Term.exprToSyntax c
      evalTactic (← `(tactic| (by_cases _h : $c) <;> try sel_ranges at *))
      let mut rest := []
      for g in ← getUnsolvedGoals do
        setGoals [g]
        go left
        rest := rest ++ (← getUnsolvedGoals)
      setGoals rest
  unless (← openChoice).isSome do throwError "no choice"
  go mostChoices

/-- One path that `omega` alone does not decide. What `sel_ranges` simplifies can already be the whole goal, so nothing after it may ask for one. -/
macro "sel_harder" : tactic => `(tactic| (
  sel_kept
  try sel_ranges at *
  all_goals first
    | omega
    | sel_by_facts
    | (sel_choices
       all_goals first
         | omega
         | sel_by_facts)))

/-- Decides every path it can; the others stay as open goals. -/
macro "sel_terms" : tactic => `(tactic| (
  sel_split
  all_goals try sel_decided
  all_goals try omega
  all_goals first
    | sel_harder
    | skip))

/-- The same for a question where one open path is already the answer: it fails at the first one and does not look at the others. -/
macro "sel_all_terms" : tactic => `(tactic| (
  sel_split
  all_goals try sel_decided
  first
    | (all_goals first
        | omega
        | sel_harder)
    | fail "a path stays open"))

macro "sel_program " fuel:num : tactic => `(tactic| (
  sel_conditions $fuel
  · decide +kernel
  · decide +kernel
  all_goals (
    intro E
    sel_terms)))

/-- The same for a rule that names exceptions, or whose method has loops with the given invariants. -/
macro "sel_outcomes " fuel:num ppSpace loops:term:max : tactic => `(tactic| (
  sel_outcome_conditions $fuel $loops
  · decide +kernel
  · decide +kernel
  all_goals (
    intro E
    sel_terms)))

end Selvage.Program
