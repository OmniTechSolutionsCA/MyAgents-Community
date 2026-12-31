import Selvage.Program.Rule

/-! A checked instruction pattern for the paired reverse traversal. Only the six decoded
    instructions below may observe the intermediate iterators. Neither escapes the call. -/
namespace Selvage.Program.Traversal

def pair : Items :=
  ⟨⟨.arg 0, [], false⟩, ⟨.arg 1, [], false⟩,
   [.value ⟨.arg 0, [], false⟩ .int32, .value ⟨.arg 1, [], false⟩ .int32],
   .binary .eq false (.param 0 .int32) (.param 1 .int32), false⟩

def rule : Contract where
  params := [.array .int32, .array .int32]
  returns := some .bool
  observe := [.isNull ⟨.arg 0, [], true⟩, .isNull ⟨.arg 1, [], true⟩]
  items := [pair]
  requires := .binary .and false (.unary .not false (.param 0 .bool)) (.unary .not false (.param 1 .bool))
  ensures := .binary .eq false (.result .bool) (.param 2 .bool)

private theorem ordered (i : Image) (v : View) (xs ys : List Value)
    (hx : ∀ x ∈ xs, HasKind i v.before .int32 x) (hy : ∀ y ∈ ys, HasKind i v.before .int32 y) :
    (xs.length == ys.length && (xs.zip ys).all fun e => pair.entries i v e.1 e.2) = decide (xs = ys) := by
  induction xs generalizing ys with
  | nil => cases ys <;> simp
  | cons x xs ih =>
    cases ys with
    | nil => simp
    | cons y ys =>
      obtain ⟨a, rfl⟩ := hx x (by simp)
      obtain ⟨b, rfl⟩ := hy y (by simp)
      have recEq := ih ys (fun z hz => hx z (List.mem_cons_of_mem _ hz)) (fun z hz => hy z (List.mem_cons_of_mem _ hz))
      have elem : pair.entries i v (.num (.i32 a)) (.num (.i32 b)) = decide (a = b) := by
        change decide (a.toInt = b.toInt) = _
        simp [BitVec.toInt_inj]
      simp only [List.length_cons, List.zip_cons_cons, List.all_cons, elem, List.cons.injEq, Value.num.injEq,
        Cil.SVal.i32.injEq]
      rw [Bool.and_left_comm, show (xs.length + 1 == ys.length + 1) = (xs.length == ys.length) by simp, recEq]
      simp

private def instructions (r e : Nat) : List (Nat × Instr × Nat) :=
  [(0, .core (.ldarg 0), 1), (1, .call r, 6), (6, .core (.ldarg 1), 7),
   (7, .call r, 12), (12, .call e, 17), (17, .core .ret, 18)]

private def answer (b : Bool) : Value := .num (.i32 (if b then 1 else 0))

private theorem retained {h : List Obj} {a : Nat} {x : Obj} (ha : h[a]? = some x) (extra : List Obj) :
    (h ++ extra)[a]? = some x := by
  rw [List.getElem?_append_left (List.getElem?_eq_some_iff.mp ha).choose]
  exact ha

set_option maxHeartbeats 1500000 in
private theorem execute (p : Program) (m : Method) (c : Code) (r e : Nat)
    (hr : p.image.method r = none) (he : p.image.method e = none)
    (ar : assoc p.image.externals r = some .reverseInts) (ae : assoc p.image.externals e = some .iteratorEqual)
    (ret : m.returns = some .bool) (code : c.instrs = instructions r e)
    (w : World) (a b : Nat) (xs ys : List Value)
    (ha : w.heap[a]? = some (.array .int32 xs)) (hb : w.heap[b]? = some (.array .int32 ys)) :
    run p 6 ⟨m, c, [.ref (some a), .ref (some b)], [], [], 0⟩ w =
      .returned (some (answer (decide (xs = ys))))
        { w with heap := w.heap ++ [.reverseIterator xs] ++ [.reverseIterator ys] } := by
  have hb' := retained hb [.reverseIterator xs]
  have first : (w.heap ++ [Obj.reverseIterator xs])[w.heap.length]? = some (.reverseIterator xs) := by simp
  have second : (w.heap ++ [Obj.reverseIterator xs] ++ [Obj.reverseIterator ys])[(w.heap ++ [Obj.reverseIterator xs]).length]? =
      some (.reverseIterator ys) := by simp only [List.getElem?_concat_length]
  have first' := retained first [.reverseIterator ys]
  cases c with
  | mk maxStack instrs regions pending =>
    change instrs = _ at code
    subst instrs
    have advance (n : Nat) (f : Frame) (w : World) (g : Frame) (w' : World)
        (h : step p f w = .next g w') : run p (n+1) f w = run p n g w' := by rw [run, h]
    let frame (pc : Nat) (s : List Value) : Frame :=
      ⟨m, ⟨maxStack, instructions r e, regions, pending⟩, [.ref (some a), .ref (some b)], [], s, pc⟩
    let w1 : World := { w with heap := w.heap ++ [.reverseIterator xs] }
    let w2 : World := { w1 with heap := w1.heap ++ [.reverseIterator ys] }
    let l := Value.ref (some w.heap.length)
    let t := Value.ref (some w1.heap.length)
    rw [advance 5 _ _ (frame 1 [.ref (some a)]) w rfl]
    rw [advance 4 _ _ (frame 6 [l]) w1 (by
      change exec p _ _ 6 (.call r) = _
      simp only [exec, hr, ar, frame, ha]
      rfl)]
    rw [advance 3 _ _ (frame 7 [.ref (some b), l]) w1 rfl]
    rw [advance 2 _ _ (frame 12 [t, l]) w2 (by
      change exec p _ _ 12 (.call r) = _
      simp only [exec, hr, ar, frame, l, w1, hb']
      rfl)]
    rw [advance 1 _ _ (frame 17 [answer (decide (xs = ys))]) w2 (by
      change exec p _ _ 17 (.call e) = _
      simp only [exec, he, ae, frame, t, l, w2, w1, first', second, Finite.recent_eq]
      rfl)]
    rw [run]
    have last (b : Bool) : step p (frame 17 [answer b]) w2 = .done (.returned (some (answer b)) w2) := by
      change exec p _ _ 18 (.core .ret) = _
      cases b <;> simp only [exec, frame, ret, answer] <;> rfl
    rw [last]; rfl

def recognized (p : Program) (r e : Nat) : Bool :=
  match p.image.method p.image.entry, assoc p.codes p.image.entry with
  | some m, some c => decide (m.params = rule.params ∧ m.returns = rule.returns ∧ m.isStatic = true ∧
      m.locals = [] ∧ c.instrs = instructions r e ∧ p.image.method r = none ∧ p.image.method e = none ∧
      assoc p.image.externals r = some .reverseInts ∧ assoc p.image.externals e = some .iteratorEqual)
  | _, _ => false

theorem verified {body : Image} {p : Program} (r e : Nat) (loaded : load body = some p)
    (valid : p.valid = true)
    (ok : (body.method body.entry).any (fun m => m.params == rule.params && m.returns == rule.returns) = true ∧
      recognized p r e = true) : rule.Obligation body := by
  refine ⟨p, loaded, valid, ok.1, ?_⟩
  have shape := ok.2
  unfold recognized at shape
  split at shape
  case _ m c hm hc =>
    obtain ⟨params, ret, _, locals, code, hr, he, ar, ae⟩ := of_decide_eq_true shape
    intro args w hw hargs _ pre
    cases hargs with
    | cons h1 rest =>
      cases rest with
      | cons h2 rest =>
        cases rest
        obtain ⟨a, rfl, ha⟩ := h1
        obtain ⟨b, rfl, hb⟩ := h2
        cases a with
        | none => exact absurd pre (by intro h; cases h)
        | some a =>
          cases b with
          | none => exact absurd pre (by intro h; cases h)
          | some b =>
            obtain ⟨xs, hx⟩ := ha a rfl
            obtain ⟨ys, hy⟩ := hb b rfl
            refine ⟨_, 6, _, _, ?_, execute p m c r e hr he ar ae ret code w a b xs ys hx hy, ?_⟩
            · simp only [enter, hm, hc, params, locals]
              rfl
            · let v : View := ⟨[.ref (some a), .ref (some b)], w.heap,
                w.heap ++ [.reverseIterator xs] ++ [.reverseIterator ys], some (answer (decide (xs = ys)))⟩
              have same : pair.read p.image v = .bool (decide (xs = ys)) := by
                have h1 : v.after[a]? = some (.array .int32 xs) := retained (retained hx _) _
                have h2 : v.after[b]? = some (.array .int32 ys) := retained (retained hy _) _
                have left : pair.left.at p.image v = some (.ref (some a)) := rfl
                have right : pair.right.at p.image v = some (.ref (some b)) := rfl
                simp only [Items.read, left, right, show pair.left.old = false from rfl,
                  show pair.right.old = false from rfl, show pair.anyOrder = false from rfl,
                  Bool.false_eq_true, ↓reduceIte, h1, h2]
                rw [ordered p.image v xs ys (hw.arrays _ _ _ _ hx).2 (hw.arrays _ _ _ _ hy).2]
              change Selvage.Holds [.bool false, .bool false, pair.read p.image v]
                (resultVal (some .bool) (some (answer (decide (xs = ys))))) rule.ensures
              rw [same]
              cases decide (xs = ys) <;> rfl
  · contradiction

end Selvage.Program.Traversal
