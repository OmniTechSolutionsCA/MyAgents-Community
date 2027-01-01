import Selvage.Program.Refines
import Selvage.Program.Satisfiable

/-!
# Small ranges: every case is run

If the types and the precondition leave few values for every parameter, the program is run in the kernel for each of them and the
postcondition is decided (`Contract.byCases`). That needs no arithmetic and no unrolling of paths: loops, calls of static methods and products of variables
are covered like everything else the model runs. The program must not touch objects or static fields (`Instr.isFree`), because then
its run is the same on every heap (`run_free`).
-/

namespace Selvage.Program
open Selvage

/-! ## Programs that do not touch the heap -/

def Instr.isFree : Instr → Bool
  | .ldfld _ | .stfld _ | .ldsfld _ | .stsfld _ | .newobj _ | .callvirt _ | .ldftn _
  | .ldlen | .ldelemI4 | .ldelemI8 | .ldelemRef | .isinst _ | .castclass _ | .address _ | .noValue | .target | .dropTarget | .nothing => false
  | _ => true

/-- What a method outside the assembly does without the heap. The described methods of .NET read or make objects. -/
def External.isFree : External → Bool
  | .objectInit | .delegateNew | .delegateInvoke _ _ | .opaque _ _ => true
  | _ => false

def Code.isFree (c : Code) : Bool := c.instrs.all fun i => i.2.1.isFree

def Res.within (u : World) : Res → Res
  | .returned v _ => .returned v u
  | .threw e _ => .threw e u
  | r => r

def Step.within (u : World) : Step → Step
  | .next f _ => .next f u
  | .call c _ r m => .call c u r m
  | .all cs _ r => .all cs u r
  | .done r => .done (r.within u)

/-- The frame runs code without heap access; what it calls or continues with does so too. -/
def Step.isFree : Step → Prop
  | .next f _ => f.code.isFree = true
  | .call c _ r _ => c.code.isFree = true ∧ r.code.isFree = true
  | .all _ _ _ => False
  | .done _ => True

theorem fetch_free {l : List (Nat × Instr × Nat)} {pc : Nat} {i : Instr} {n : Nat} (h : l.all (fun i => i.2.1.isFree) = true)
    (hf : fetch l pc = some (i, n)) : i.isFree = true := by
  induction l with
  | nil => cases hf
  | cons a l ih =>
    simp only [List.all_cons, Bool.and_eq_true] at h
    simp only [fetch] at hf
    split at hf
    · cases hf; exact h.1
    · exact ih h.2 hf

theorem enter_free {p : Program} {t : Nat} {args : List Value} {f : Frame} (hp : p.codes.all (·.2.isFree) = true)
    (h : enter p t args = some f) : f.code.isFree = true := by
  unfold enter at h
  split at h
  · rename_i m c hm hc
    split at h
    · cases h; exact List.all_eq_true.mp hp _ (assoc_mem hc)
    · cases h
  · cases h

theorem leave_free {c : Code} (pc t : Nat) (h : c.isFree = true) : (c.leave pc t).1.isFree = true := by
  unfold Code.leave; split <;> exact h

theorem exec_free {p : Program} (hp : p.codes.all (·.2.isFree) = true) (hx : p.image.externals.all (·.2.isFree) = true) {f : Frame} (hf : f.code.isFree = true) {i : Instr}
    (hi : i.isFree = true) (n : Nat) (w u : World) : exec p f u n i = (exec p f w n i).within u ∧ (exec p f w n i).isFree := by
  cases i <;> simp only [Instr.isFree, Bool.false_eq_true] at hi
  case call t =>
    simp only [exec]
    split
    · split
      · split
        · rename_i he; exact ⟨rfl, enter_free hp he, hf⟩
        · exact ⟨rfl, trivial⟩
      · exact ⟨rfl, trivial⟩
    · cases he : assoc p.image.externals t with
      | none => exact ⟨rfl, trivial⟩
      | some e =>
        have := List.all_eq_true.mp hx _ (assoc_mem he)
        cases e <;> simp only [External.isFree, Bool.false_eq_true] at this <;>
          (repeat' split) <;> first | exact ⟨rfl, hf⟩ | exact ⟨rfl, trivial⟩ | simp_all
  all_goals
    simp only [exec]
    repeat' split
    all_goals first | exact ⟨rfl, leave_free _ _ hf⟩ | exact ⟨rfl, hf⟩ | exact ⟨rfl, trivial⟩

theorem land_free {i : Image} {c c' : Code} {pc pc' : Nat} {e : Exn} {x : Bool} (hc : c.isFree = true) (h : c.land i pc e = .handler c' pc' x) :
    c'.isFree = true := by
  unfold Code.land at h
  generalize c.regions = rs at h
  induction rs with
  | nil => cases h
  | cons r rest ih =>
    simp only [Code.land.go] at h
    repeat' split at h
    all_goals first | (cases h; exact hc) | exact ih h | cases h

theorem handle_free {p : Program} {f : Frame} {go : Frame → World → Res} {u : World} (hf : f.code.isFree = true)
    (h : ∀ g : Frame, g.code.isFree = true → ∀ w, go g u = (go g w).within u) (r : Res) :
    f.handle p go (r.within u) = (f.handle p go r).within u := by
  cases r with
  | threw e w' =>
    simp only [Res.within, Frame.handle]
    split
    · rename_i hl; exact h _ (land_free hf hl) w'
    · rfl
    · rfl
  | _ => rfl

theorem run_free {p : Program} (hp : p.codes.all (·.2.isFree) = true) (hx : p.image.externals.all (·.2.isFree) = true) (u : World) : ∀ (fuel : Nat) {f : Frame}, f.code.isFree = true →
    ∀ w, run p fuel f u = (run p fuel f w).within u
  | 0, _, _, _ => rfl
  | fuel + 1, f, hf, w => by
    have hstep : step p f u = (step p f w).within u ∧ (step p f w).isFree := by
      unfold step
      split
      · exact ⟨rfl, trivial⟩
      · rename_i i n h; exact exec_free hp hx hf (fetch_free hf h) n w u
    have handled := handle_free (p := p) (go := run p fuel) (u := u) hf (fun g hg w => run_free hp hx u fuel hg w)
    simp only [run, hstep.1]
    have hfree := hstep.2
    cases h : step p f w with
    | next f' w' => rw [h] at hfree; simp only [Step.within]; exact run_free hp hx u fuel hfree w'
    | all cs w' r => rw [h] at hfree; exact hfree.elim
    | done r => exact handled r
    | call c w' r m =>
      rw [h] at hfree
      simp only [Step.within]
      rw [run_free hp hx u fuel hfree.1 w']
      cases run p fuel c w' with
      | returned v w'' =>
        simp only [Res.within]
        have : (r.push (m.or v)).code.isFree = true := by cases m.or v <;> exact hfree.2
        exact run_free hp hx u fuel this w''
      | threw e w'' => exact handled (.threw e w'')
      | _ => rfl

/-! ## What a precondition says about a parameter -/

abbrev Span := Int × Int

def _root_.Selvage.Val.lies (s : Span) : Val → Prop
  | .int32 b => s.1 ≤ b.toInt ∧ b.toInt ≤ s.2
  | .int64 b => s.1 ≤ b.toInt ∧ b.toInt ≤ s.2
  | .uint32 b => s.1 ≤ b.toNat ∧ b.toNat ≤ s.2
  | .uint64 b => s.1 ≤ b.toNat ∧ b.toNat ≤ s.2
  | .bool _ => True

def always : Span := (-2 ^ 63, 2 ^ 64 - 1)

/-- The parameter `i`, also widened. -/
def isParam (i : Nat) : Expr → Bool
  | .param j _ => i == j
  | .widen e | .widenUn e => isParam i e
  | _ => false

def literal : Expr → Option Int
  | .const (.int32 b) => some b.toInt
  | .const (.int64 b) => some b.toInt
  | .const (.uint32 b) | .const (.uint64 b) => some b.toNat
  | .widen e | .widenUn e => literal e
  | _ => none

/-- The values parameter `i` can have if the expression holds: an interval that contains them all. -/
def span (i : Nat) : Expr → Span
  | .binary .and _ a b => (max (span i a).1 (span i b).1, min (span i a).2 (span i b).2)
  | .binary .or _ a b => (min (span i a).1 (span i b).1, max (span i a).2 (span i b).2)
  | .binary op _ a b =>
    if isParam i a then match literal b with
      | some n => side op n
      | none => always
    else if isParam i b then match literal a with
      | some n => side (turn op) n
      | none => always
    else always
  | _ => always
where
  side (op : Op2) (n : Int) : Span := match op with
    | .eq => (n, n)
    | .lt => (always.1, n - 1)
    | .le => (always.1, n)
    | .gt => (n + 1, always.2)
    | .ge => (n, always.2)
    | _ => always
  turn : Op2 → Op2
    | .lt => .gt
    | .le => .ge
    | .gt => .lt
    | .ge => .le
    | op => op

def _root_.Selvage.Val.number : Val → Option Int
  | .int32 b | .int64 b => some b.toInt
  | .uint32 b | .uint64 b => some b.toNat
  | .bool _ => none

theorem lies_always (v : Val) : v.lies always := by
  cases v with
  | bool => trivial
  | int32 b => have := in32_toInt b; unfold In32 at this; simp only [Selvage.Val.lies, always]; omega
  | int64 b => have := in64_toInt b; unfold In64 at this; simp only [Selvage.Val.lies, always]; omega
  | uint32 b => have := b.isLt; simp only [Selvage.Val.lies, always]; omega
  | uint64 b => have := b.isLt; simp only [Selvage.Val.lies, always]; omega

theorem lies_of {v : Val} {s : Span} (h : ∀ n, v.number = some n → s.1 ≤ n ∧ n ≤ s.2) : v.lies s := by
  cases v with
  | bool => trivial
  | int32 b => exact h _ rfl
  | int64 b => exact h _ rfl
  | uint32 b => exact h _ rfl
  | uint64 b => exact h _ rfl

theorem widened {b : BitVec 32} : (BitVec.ofInt 64 b.toInt).toInt = b.toInt := toInt_ofInt64 (by have := in32_toInt b; unfold In32 at this; unfold In64; omega)

theorem widenedUn {b : BitVec 32} : (BitVec.ofInt 64 (b.toNat : Int)).toInt = b.toNat ∧ ((BitVec.ofInt 64 (b.toNat : Int)).toNat : Int) = b.toNat := by
  have := b.isLt; exact ⟨toInt_ofInt64 (by unfold In64; omega), toNat_ofInt_u64 (by unfold InU64; omega)⟩

theorem isParam_sound {i : Nat} {ps : List Val} {v : Val} (hv : ps[i]? = some v) : ∀ (e : Expr) {x : Val}, isParam i e = true →
    eval ps none e = .ok x → x.number = v.number
  | .param j ty, x, h, he => by
    simp only [isParam, beq_iff_eq] at h; subst h
    simp only [eval, hv] at he
    split at he <;> cases he; rfl
  | .widen e, x, h, he => by
    simp only [eval] at he
    split at he
    · rename_i a ha
      cases he
      rw [← isParam_sound hv e h ha]
      simp only [Selvage.Val.number, widened]
    · rename_i a ha
      cases he
      rw [← isParam_sound hv e h ha]
      simp only [Selvage.Val.number, widenedUn]
    · cases he
    · cases he
  | .widenUn e, x, h, he => by
    simp only [eval] at he
    split at he
    · rename_i a ha
      cases he
      rw [← isParam_sound hv e h ha]
      simp only [Selvage.Val.number, widenedUn]
    · cases he
    · cases he
  | .const _, _, h, _ | .result _, _, h, _ | .unary _ _ _, _, h, _ | .binary _ _ _ _, _, h, _ | .cond _ _ _, _, h, _ => by simp [isParam] at h

theorem literal_sound {ps : List Val} : ∀ (e : Expr) {n : Int} {x : Val}, literal e = some n → eval ps none e = .ok x → x.number = some n
  | .const (.int32 _), _, _, h, he | .const (.int64 _), _, _, h, he | .const (.uint32 _), _, _, h, he | .const (.uint64 _), _, _, h, he => by cases h; cases he; rfl
  | .const (.bool _), _, _, h, _ => by cases h
  | .widen e, n, x, h, he => by
    simp only [eval] at he
    split at he
    · rename_i a ha
      cases he
      rw [← literal_sound e h ha]
      simp only [Selvage.Val.number, widened]
    · rename_i a ha
      cases he
      rw [← literal_sound e h ha]
      simp only [Selvage.Val.number, widenedUn]
    · cases he
    · cases he
  | .widenUn e, n, x, h, he => by
    simp only [eval] at he
    split at he
    · rename_i a ha
      cases he
      rw [← literal_sound e h ha]
      simp only [Selvage.Val.number, widenedUn]
    · cases he
    · cases he
  | .param _ _, _, _, h, _ | .result _, _, _, h, _ | .unary _ _ _, _, _, h, _ | .binary _ _ _ _, _, _, h, _ | .cond _ _ _, _, _, h, _ => by cases h

theorem side_sound {op : Op2} {c : Bool} {x y : Val} {m n : Int} (hx : x.number = some m) (hy : y.number = some n)
    (h : Selvage.binop op c x y = .ok (.bool true)) (hm : always.1 ≤ m ∧ m ≤ always.2) : (span.side op n).1 ≤ m ∧ m ≤ (span.side op n).2 := by
  cases x <;> cases y <;> simp only [Selvage.Val.number, reduceCtorEq, Option.some.injEq] at hx hy <;> subst hx <;> subst hy <;>
    cases op <;> simp [Selvage.binop, numeric] at h <;> simp only [span.side] <;> simp only [always] at hm ⊢ <;> omega

theorem turn_sound {op : Op2} {c : Bool} {x y : Val} {m n : Int} (hx : x.number = some m) (hy : y.number = some n)
    (h : Selvage.binop op c y x = .ok (.bool true)) (hm : always.1 ≤ m ∧ m ≤ always.2) : (span.side (span.turn op) n).1 ≤ m ∧ m ≤ (span.side (span.turn op) n).2 := by
  cases x <;> cases y <;> simp only [Selvage.Val.number, reduceCtorEq, Option.some.injEq] at hx hy <;> subst hx <;> subst hy <;>
    cases op <;> simp [Selvage.binop, numeric] at h <;> simp only [span.side, span.turn] <;> simp only [always] at hm ⊢ <;> omega

theorem span_sound {i : Nat} {ps : List Val} {v : Val} (hv : ps[i]? = some v) : ∀ e : Expr, eval ps none e = .ok (.bool true) → v.lies (span i e)
  | .binary .and _ a b, h => by
    simp only [eval] at h
    split at h
    · cases h
    · rename_i ha
      split at h
      · rename_i hb
        cases h
        have ha := span_sound hv a ha
        have hb := span_sound hv b hb
        refine lies_of fun n hn => ?_
        cases v <;> cases hn <;> simp only [Selvage.Val.lies] at ha hb <;> simp only [span] <;> omega
      · cases h
      · cases h
    · cases h
    · cases h
  | .binary .or _ a b, h => by
    simp only [eval] at h
    split at h
    · rename_i ha
      have ha := span_sound hv a ha
      refine lies_of fun n hn => ?_
      cases v <;> cases hn <;> simp only [Selvage.Val.lies] at ha <;> simp only [span] <;> omega
    · split at h
      · rename_i hb
        cases h
        have hb := span_sound hv b hb
        refine lies_of fun n hn => ?_
        cases v <;> cases hn <;> simp only [Selvage.Val.lies] at hb <;> simp only [span] <;> omega
      · cases h
      · cases h
    · cases h
    · cases h
  | .binary .add c a b, h | .binary .sub c a b, h | .binary .mul c a b, h | .binary .div c a b, h | .binary .rem c a b, h | .binary .bitAnd c a b, h | .binary .bitOr c a b, h | .binary .bitXor c a b, h
  | .binary .eq c a b, h | .binary .ne c a b, h | .binary .lt c a b, h
  | .binary .le c a b, h | .binary .gt c a b, h | .binary .ge c a b, h => by
    simp only [eval] at h
    split at h
    case h_2 => cases h
    rename_i x hx
    split at h
    case h_2 => cases h
    rename_i y hy
    simp only [span]
    split
    · rename_i hp
      split
      · rename_i n hn
        have e := isParam_sound hv a hp hx
        refine lies_of fun m hm => side_sound (e.trans hm) (literal_sound b hn hy) h ?_
        have := lies_always v; cases v <;> cases hm <;> exact this
      · exact lies_always v
    · split
      · rename_i hp
        split
        · rename_i n hn
          have e := isParam_sound hv b hp hy
          refine lies_of fun m hm => turn_sound (e.trans hm) (literal_sound a hn hx) h ?_
          have := lies_always v; cases v <;> cases hm <;> exact this
        · exact lies_always v
      · exact lies_always v
  | .const _, _ | .param _ _, _ | .result _, _ | .unary _ _ _, _ | .cond _ _ _, _ | .widen _, _ | .widenUn _, _ => lies_always v

/-! ## All cases -/

def ints (lo hi : Int) : List Int := (List.range (hi - lo + 1).toNat).map fun (n : Nat) => lo + (n : Int)

theorem mem_ints {lo hi n : Int} (h : lo ≤ n ∧ n ≤ hi) : n ∈ ints lo hi :=
  List.mem_map.mpr ⟨(n - lo).toNat, List.mem_range.mpr (by omega), by omega⟩

/-- The values of a type that lie in an interval. -/
def Kind.values (s : Span) : Kind → List Value
  | .bool => [.num (.i32 0), .num (.i32 1)]
  | .int32 => (ints (max s.1 (-2 ^ 31)) (min s.2 (2 ^ 31 - 1))).map fun n => .num (.i32 (BitVec.ofInt 32 n))
  | .int64 => (ints s.1 s.2).map fun n => .num (.i64 (BitVec.ofInt 64 n))
  | .num t => (ints (max s.1 t.range.1) (min s.2 t.range.2)).map fun n => .num (bits t.wide n)
  | _ => []

def every : List (List Value) → (List Value → Bool) → Bool
  | [], f => f []
  | vs :: rest, f => vs.all fun v => every rest fun args => f (v :: args)

/-- The contract reads its arguments, each once and in order, and they are numbers and truth values. -/
def plainAt (n : Nat) : List Kind → List Observation → Bool
  | [], [] => true
  | k :: ks, .value ⟨.arg m, [], true⟩ ty :: os => m == n && scalarTy (some k) == some ty && plainAt (n + 1) ks os
  | _, _ => false

def noWorld : World := ⟨[], fun _ => .ref none⟩

def caseHolds (c : Contract) (p : Program) (fuel : Nat) (args : List Value) : Bool :=
  let seen := c.observe.map (·.read p.image ⟨args, [], [], none⟩)
  if Selvage.Holds seen none c.requires then
    match enter p p.image.entry args with
    | none => false
    | some f => match run p fuel f noWorld with
      | .returned v _ => decide (Selvage.Holds seen (resultVal c.returns v) c.ensures)
      | _ => false
  else true

def spans (e : Expr) : List Kind → Nat → List (List Value)
  | [], _ => []
  | k :: ks, n => k.values (span n e) :: spans e ks (n + 1)

/-- Runs the program for every argument the precondition can admit. -/
def allCases (c : Contract) (p : Program) (fuel : Nat) : Bool :=
  c.items.isEmpty && p.codes.all (·.2.isFree) && p.image.externals.all (·.2.isFree) && plainAt 0 c.params c.observe && every (spans c.requires c.params 0) (caseHolds c p fuel)

theorem plain_read {i : Image} {a : List Value} {b x b' x' : List Obj} {r r' : Option Value} : ∀ {ks : List Kind} {os : List Observation} {n : Nat},
    plainAt n ks os = true → os.map (·.read i ⟨a, b, x, r⟩) = os.map (·.read i ⟨a, b', x', r'⟩)
  | [], [], _, _ => rfl
  | [], _ :: _, _, h | _ :: _, [], _, h => by simp [plainAt] at h
  | k :: ks, o :: os, n, h => by
    unfold plainAt at h
    split at h
    · cases ‹_ :: _ = []›
    · rename_i e1 e2
      cases e1; cases e2
      simp only [Bool.and_eq_true] at h
      rw [List.map_cons, List.map_cons, plain_read h.2]
      rfl
    · cases h

theorem every_sound {f : List Value → Bool} : ∀ {l : List (List Value)} {args : List Value}, every l f = true → args.length = l.length →
    (∀ (i : Nat) (vs : List Value) (v : Value), l[i]? = some vs → args[i]? = some v → v ∈ vs) → f args = true
  | [], [], h, _, _ => h
  | vs :: l, v :: args, h, hl, hm => by
    simp only [every, List.all_eq_true] at h
    exact every_sound (f := fun args => f (v :: args)) (h v (hm 0 vs v rfl rfl)) (by simpa using hl) fun i ws w a b => hm (i + 1) ws w (by simpa using a) (by simpa using b)

theorem spans_length (e : Expr) : ∀ (ks : List Kind) (n : Nat), (spans e ks n).length = ks.length
  | [], _ => rfl
  | _ :: ks, n => by simp [spans, spans_length e ks (n + 1)]

theorem spans_get {e : Expr} : ∀ {ks : List Kind} {n i : Nat} {vs : List Value}, (spans e ks n)[i]? = some vs → ∃ k, ks[i]? = some k ∧ vs = k.values (span (n + i) e)
  | [], _, _, _, h => by simp [spans] at h
  | k :: ks, n, 0, vs, h => by simp [spans] at h; exact ⟨k, rfl, h.symm⟩
  | k :: ks, n, i + 1, vs, h => by
    obtain ⟨k', hk, hv⟩ := spans_get (n := n + 1) (by simpa [spans] using h)
    exact ⟨k', by simpa using hk, by rw [hv]; congr 2; omega⟩

theorem plain_get : ∀ {ks : List Kind} {os : List Observation} {n i : Nat} {k : Kind}, plainAt n ks os = true → ks[i]? = some k →
    ∃ ty, os[i]? = some (.value ⟨.arg (n + i), [], true⟩ ty) ∧ scalarTy (some k) = some ty
  | [], _, _, _, _, _, h => by simp at h
  | _ :: _, [], _, _, _, h, _ => by simp [plainAt] at h
  | k :: ks, o :: os, n, i, k', h, hk => by
    unfold plainAt at h
    split at h
    · cases ‹_ :: _ = []›
    · rename_i e1 e2
      cases e1; cases e2
      simp only [Bool.and_eq_true, beq_iff_eq] at h
      cases i with
      | zero => simp at hk; subst hk; exact ⟨_, by rw [h.1.1]; rfl, h.1.2⟩
      | succ i =>
        obtain ⟨ty, ho, hs⟩ := plain_get h.2 (by simpa using hk)
        exact ⟨ty, by rw [List.getElem?_cons_succ, ho]; congr 4; omega, hs⟩
    · cases h

theorem values_sound {i : Image} {heap : List Obj} {k : Kind} {v : Value} {ty : Ty} {x : Val} {s : Span} (hv : HasKind i heap k v) (hk : scalarTy (some k) = some ty)
    (hx : toVal ty v = some x) (hs : x.lies s) : v ∈ k.values s := by
  cases k <;> cases hk
  · rcases hv with rfl | rfl <;> simp [Kind.values]
  · obtain ⟨b, rfl⟩ := hv
    cases hx
    have := in32_toInt b; unfold In32 at this
    exact List.mem_map.mpr ⟨b.toInt, mem_ints (by simp only [Selvage.Val.lies] at hs; omega), by rw [BitVec.ofInt_toInt]⟩
  · obtain ⟨b, rfl⟩ := hv
    cases hx
    exact List.mem_map.mpr ⟨b.toInt, mem_ints hs, by rw [BitVec.ofInt_toInt]⟩
  · rename_i t
    obtain ⟨b, rfl, hw, hlo, hhi⟩ := hv
    have back32 (c : BitVec 32) : BitVec.ofInt 32 (c.toNat : Int) = c := by
      apply BitVec.eq_of_toNat_eq; have := toNat_ofInt32 (c.toNat : Int); have := c.isLt; omega
    have back64 (c : BitVec 64) : BitVec.ofInt 64 (c.toNat : Int) = c := by
      apply BitVec.eq_of_toNat_eq; have := toNat_ofInt64 (c.toNat : Int); have := c.isLt; omega
    cases b with
    | i32 b =>
      have := b.isLt
      cases t <;> simp only [wide, NumTy.wide, reduceCtorEq] at hw <;> cases hx <;> simp only [Selvage.Val.lies] at hs <;> simp only [signed, NumTy.slot, NumTy.range] at hlo hhi
      all_goals first
        | exact List.mem_map.mpr ⟨b.toInt, mem_ints (by simp only [NumTy.range]; omega), by simp only [bits, NumTy.wide, Bool.false_eq_true, ite_false, BitVec.ofInt_toInt]⟩
        | exact List.mem_map.mpr ⟨b.toNat, mem_ints (by simp only [NumTy.range]; omega), by simp only [bits, NumTy.wide, Bool.false_eq_true, ite_false, back32]⟩
    | i64 b =>
      have := b.isLt
      cases t <;> simp only [wide, NumTy.wide, reduceCtorEq] at hw <;> cases hx <;> simp only [Selvage.Val.lies] at hs <;> simp only [signed, NumTy.slot, NumTy.range] at hlo hhi
      all_goals first
        | exact List.mem_map.mpr ⟨b.toInt, mem_ints (by simp only [NumTy.range]; omega), by simp only [bits, NumTy.wide, ite_true, BitVec.ofInt_toInt]⟩
        | exact List.mem_map.mpr ⟨b.toNat, mem_ints (by simp only [NumTy.range]; omega), by simp only [bits, NumTy.wide, ite_true, back64]⟩

theorem byCases {c : Contract} {p : Program} (fuel : Nat) (h : allCases c p fuel = true) : Holds c p := by
  simp only [allCases, Bool.and_eq_true, List.isEmpty_iff] at h
  obtain ⟨⟨⟨⟨hitems, hfree⟩, hext⟩, hplain⟩, hall⟩ := h
  have read (v : View) : c.read p.image v = c.observe.map (·.read p.image v) := by simp [Contract.read, hitems]
  intro args w _ hargs _ hreq
  rw [read] at hreq
  have hcase : caseHolds c p fuel args = true := by
    refine every_sound hall (by rw [spans_length, hargs.length]) fun i vs v hvs hv => ?_
    obtain ⟨k, hk, rfl⟩ := spans_get hvs
    obtain ⟨ty, ho, hty⟩ := plain_get hplain hk
    obtain ⟨v', hv', hkind⟩ := hargs.get hk
    rw [hv] at hv'; cases hv'
    simp only [Nat.zero_add] at ho ⊢
    have hs := sure_reads (v := ⟨args, w.heap, w.heap, none⟩) (old := true) hargs (by rw [hk]; exact hty)
    obtain ⟨x, hx⟩ := Option.isSome_iff_exists.mp hs
    have hread : (c.observe.map (·.read p.image ⟨args, w.heap, w.heap, none⟩))[i]? = some x := by
      rw [List.getElem?_map, ho]; simp only [Option.map_some, Observation.read, hx, Option.getD_some]
    refine values_sound hkind hty ?_ (span_sound hread _ hreq)
    simpa [Place.at, hv, deref] using hx
  have same := fun b x r => plain_read (i := p.image) (a := args) (b := b) (x := x) (b' := []) (x' := []) (r := r) (r' := none) hplain
  unfold caseHolds at hcase
  rw [same] at hreq
  simp only [hreq, ↓reduceIte] at hcase
  split at hcase
  · cases hcase
  · rename_i f hf
    split at hcase
    · rename_i v w' hrun
      refine ⟨f, fuel, v, w, hf, ?_, ?_⟩
      · rw [run_free hfree hext w fuel (enter_free hfree hf) noWorld, hrun]; rfl
      · rw [read, same]; exact of_decide_eq_true hcase
    · cases hcase

theorem obligation_byCases {c : Contract} {body : Image} {p : Program} (fuel : Nat) (hload : load body = some p) (hvalid : p.valid = true)
    (htypes : (body.method body.entry).any (fun m => m.params == c.params && m.returns == c.returns) = true) (h : allCases c p fuel = true) :
    c.Obligation body := ⟨p, hload, hvalid, htypes, byCases fuel h⟩

open Lean Meta Elab Tactic in
/-- `sel_cases n` proves the obligation of a program by running it for every admitted input; `n` bounds the instructions of a run. -/
elab "sel_cases " fuel:num : tactic => withMainContext do
  let goal ← getMainGoal
  let some (c, body) := (← whnfR (← instantiateMVars (← goal.getType))).app2? ``Contract.Obligation | throwError "not an obligation about a program"
  let some p := load (← readValue body) | throwError "the program lies outside the profile"
  let program := toExpr p
  let loaded ← byKernel (← mkEq (← mkAppM ``load #[body]) (← mkAppM ``Option.some #[program])) (← mkAppM ``Option.some #[program])
  replaceMainGoal (← goal.apply (← mkAppOptM ``obligation_byCases #[c, body, program, mkRawNatLit fuel.getNat, loaded]))
  evalTactic (← `(tactic| all_goals decide +kernel))

end Selvage.Program
