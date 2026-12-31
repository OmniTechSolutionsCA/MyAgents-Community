import Selvage.Program.Tactic

/-!
# Comparing two contracts of the same method

`new.Refines old`: the new contract demands at most as much and promises at least as much. Then a method that satisfies the new one
satisfies the old one, whatever its body is (`Refines.obligation`). `sel_refines` proves it with the terms and with `omega`, as `sel_program`
proves a rule. No rule rests on this file; it is for the message about a changed contract (SEL4004).

Both contracts read the same observations, in the same order. What an observation yields is a value of its type, or, if its place does
not exist, one of another type; nothing else about it is used, so a refinement that holds only because of how places depend on each other stays open.
Contracts that compare arrays entry by entry are not covered.
-/

namespace Selvage.Program
open Selvage

def Observation.ty : Observation → Ty
  | .value _ ty => ty
  | _ => .bool

/-- Reads only the state before the call. -/
def Observation.isBefore : Observation → Bool
  | .value p _ | .isNull p => p.old && p.root != .result
  | .same p q => p.old && p.root != .result && q.old && q.root != .result

def scalarTy : Option Kind → Option Ty
  | some .bool => some .bool
  | some .int32 => some .int32
  | some .int64 => some .int64
  | some (.num t) => some t.ty
  | _ => none

/-- Every parameter the expression reads satisfies `f`, and it reads the result only with the type `r`. -/
def reads (f : Nat → Bool) (r : Option Ty) : Expr → Bool
  | .const _ => true
  | .param i _ => f i
  | .result ty => r == some ty
  | .unary _ _ a | .widen a | .widenUn a => reads f r a
  | .binary _ _ a b => reads f r a && reads f r b
  | .cond a b c => reads f r a && reads f r b && reads f r c

/-- An argument of value type always has its value. Every other place can be missing. -/
def Observation.sure (params : List Kind) : Observation → Bool
  | .value ⟨.arg n, [], _⟩ ty => scalarTy params[n]? == some ty
  | _ => false

def Observed (o : Ty × Bool) (v : Val) : Prop := v.ty = o.1 ∨ (o.2 = false ∧ v = missing o.1)

def Observation.about (params : List Kind) (o : Observation) : Ty × Bool := (o.ty, o.sure params)

def Refines (new old : Contract) : Prop :=
  (new.params = old.params ∧ new.returns = old.returns ∧ new.observe = old.observe ∧ new.items = [] ∧ old.items = [] ∧
    (∀ e ∈ [new.requires, old.requires], reads (fun i => (old.observe[i]?).any (·.isBefore)) none e = true)) ∧
  ∀ (vals : List Val) (res : Option Val), vals.length = old.observe.length → (∀ (i : Nat) (o : Observation) (v : Val), old.observe[i]? = some o → vals[i]? = some v → Observed (o.about old.params) v) →
    (∀ v, res = some v → scalarTy old.returns = some v.ty) → Selvage.Holds vals none old.requires →
    Selvage.Holds vals none new.requires ∧ (Selvage.Holds vals res new.ensures → Selvage.Holds vals res old.ensures)

theorem eval_congr {f : Nat → Bool} {ps qs : List Val} {r : Option Val} {t : Option Ty} (h : ∀ i, f i = true → ps[i]? = qs[i]?) :
    ∀ e, reads f t e = true → eval ps r e = eval qs r e
  | .const _, _ => rfl
  | .param i _, e => by simp only [eval, h i e]
  | .result _, _ => rfl
  | .unary _ _ a, e => by simp only [eval, eval_congr h a e]
  | .widen a, e => by simp only [eval, eval_congr h a e]
  | .widenUn a, e => by simp only [eval, eval_congr h a e]
  | .binary op _ a b, e => by
    simp only [reads, Bool.and_eq_true] at e
    cases op <;> simp only [eval, eval_congr h a e.1, eval_congr h b e.2]
  | .cond a b c, e => by
    simp only [reads, Bool.and_eq_true] at e
    simp only [eval, eval_congr h a e.1.1, eval_congr h b e.1.2, eval_congr h c e.2]

theorem eval_noResult {f : Nat → Bool} {r : Option Val} (ps : List Val) : ∀ e, reads f none e = true → eval ps r e = eval ps none e
  | .const _, _ => rfl
  | .param _ _, _ => rfl
  | .result _, e => by simp [reads] at e
  | .unary _ _ a, e => by simp only [eval, eval_noResult ps a e]
  | .widen a, e => by simp only [eval, eval_noResult ps a e]
  | .widenUn a, e => by simp only [eval, eval_noResult ps a e]
  | .binary op _ a b, e => by
    simp only [reads, Bool.and_eq_true] at e
    cases op <;> simp only [eval, eval_noResult ps a e.1, eval_noResult ps b e.2]
  | .cond a b c, e => by
    simp only [reads, Bool.and_eq_true] at e
    simp only [eval, eval_noResult ps a e.1.1, eval_noResult ps b e.1.2, eval_noResult ps c e.2]

theorem at_before {i : Image} {p : Place} {a : List Value} {b x y : List Obj} {r s : Option Value} (ho : p.old = true) (hr : p.root ≠ .result) :
    p.at i ⟨a, b, x, r⟩ = p.at i ⟨a, b, y, s⟩ := by
  cases p with | mk root fields old => cases root <;> simp_all [Place.at]

theorem read_before {i : Image} {o : Observation} {a : List Value} {b x y : List Obj} {r s : Option Value} (h : o.isBefore = true) :
    o.read i ⟨a, b, x, r⟩ = o.read i ⟨a, b, y, s⟩ := by
  cases o <;> simp only [Observation.isBefore, Bool.and_eq_true, bne_iff_ne] at h <;> simp only [Observation.read]
  · rw [at_before (x := x) (y := y) (r := r) (s := s) h.1 h.2]
  · rw [at_before (x := x) (y := y) (r := r) (s := s) h.1 h.2]
  · rw [at_before (x := x) (y := y) (r := r) (s := s) h.1.1.1 h.1.1.2, at_before (x := x) (y := y) (r := r) (s := s) h.1.2 h.2]

theorem toVal_ty {ty : Ty} {v : Value} {x : Val} (h : toVal ty v = some x) : x.ty = ty := by
  unfold toVal at h
  split at h
  · split at h
    · cases h; rfl
    · split at h <;> cases h; rfl
  · cases h; rfl
  · cases h; rfl
  · cases h; rfl
  · cases h; rfl
  · cases h

theorem ArgsOk.get {i : Image} {heap : List Obj} {ks : List Kind} {vs : List Value} (h : ArgsOk i heap ks vs) {n : Nat} {k : Kind}
    (hk : ks[n]? = some k) : ∃ v, vs[n]? = some v ∧ HasKind i heap k v := by
  induction h generalizing n with
  | nil => simp at hk
  | cons h _ ih => cases n with
    | zero => simp at hk; subst hk; exact ⟨_, rfl, h⟩
    | succ n => simp at hk; simpa using ih hk

theorem sure_reads {i : Image} {v : View} {heap : List Obj} {params : List Kind} {n : Nat} {old : Bool} {ty : Ty} (ha : ArgsOk i heap params v.args)
    (h : scalarTy params[n]? = some ty) : (((⟨.arg n, [], old⟩ : Place).at i v).bind (toVal ty)).isSome = true := by
  cases hk : params[n]? with
  | none => rw [hk] at h; cases h
  | some k =>
    obtain ⟨a, ha', hv⟩ := ha.get hk
    rw [hk] at h
    simp only [Place.at, ha', deref]
    cases k <;> cases h
    · rcases hv with rfl | rfl <;> simp [toVal]
    · obtain ⟨b, rfl⟩ := hv; simp [toVal]
    · obtain ⟨b, rfl⟩ := hv; simp [toVal]
    · rename_i t
      obtain ⟨b, rfl, hw, _⟩ := hv
      cases b <;> cases t <;> simp only [wide, NumTy.wide, reduceCtorEq] at hw <;> simp [NumTy.ty, toVal]

theorem read_observed (i : Image) (v : View) {heap : List Obj} {params : List Kind} (ha : ArgsOk i heap params v.args) (o : Observation) :
    Observed (o.about params) (o.read i v) := by
  cases o with
  | value p ty =>
    simp only [Observation.read, Observation.ty, Observation.about]
    cases h : (p.at i v).bind (toVal ty) with
    | none =>
      refine .inr ⟨?_, rfl⟩
      obtain ⟨root, fields, old⟩ := p
      cases root <;> cases fields <;> simp only [Observation.sure]
      rw [Bool.eq_false_iff]; intro hs
      have := sure_reads (old := old) ha (by simpa using hs)
      rw [h] at this; cases this
    | some x =>
      obtain ⟨w, _, hx⟩ := Option.bind_eq_some_iff.mp h
      exact .inl (toVal_ty hx)
  | isNull p => simp only [Observation.read, Observation.about, Observation.ty]; split; exact .inl rfl; exact .inr ⟨rfl, rfl⟩
  | same p q => simp only [Observation.read, Observation.about, Observation.ty]; split; exact .inl rfl; exact .inr ⟨rfl, rfl⟩

theorem resultVal_ty {k : Option Kind} {r : Option Value} {v : Val} (h : resultVal k r = some v) : scalarTy k = some v.ty := by
  unfold resultVal at h
  split at h
  · rw [toVal_ty h]; rfl
  · rw [toVal_ty h]; rfl
  · rw [toVal_ty h]; rfl
  · rw [toVal_ty h]; rfl
  · cases h

/-- Whatever the body is: a method that satisfies the new contract satisfies the old one. -/
theorem Refines.obligation {new old : Contract} {body : Image} (h : Refines new old) : new.Obligation body → old.Obligation body := by
  obtain ⟨⟨hp, hr, ho, hni, hoi, before⟩, h⟩ := h
  rintro ⟨p, hload, hvalid, htypes, hold⟩
  have readNew (v : View) : new.read p.image v = old.observe.map (·.read p.image v) := by simp [Contract.read, hni, ho]
  have readOld (v : View) : old.read p.image v = old.observe.map (·.read p.image v) := by simp [Contract.read, hoi]
  refine ⟨p, hload, hvalid, by rw [← hp, ← hr]; exact htypes, fun args w hw hargs hthis hreq => ?_⟩
  rw [readOld] at hreq
  have read (v : View) (hv : v.args = args) : (∀ (i : Nat) (o : Observation) (x : Val), old.observe[i]? = some o → (old.observe.map (·.read p.image v))[i]? = some x → Observed (o.about old.params) x) := by
    intro i o x hi hx
    rw [List.getElem?_map, hi] at hx; cases hx
    exact read_observed _ _ (heap := w.heap) (by rw [hv]; exact hargs) _
  obtain ⟨hreq', _⟩ := h _ none (by simp) (read ⟨args, w.heap, w.heap, none⟩ rfl) (by intro v hv; cases hv) hreq
  obtain ⟨frame, fuel, v, w', henter, hrun, hens⟩ := hold args w hw (hp ▸ hargs) hthis (by rw [readNew]; exact hreq')
  refine ⟨frame, fuel, v, w', henter, hrun, ?_⟩
  rw [readOld]
  have hreq'' : Selvage.Holds (old.observe.map (·.read p.image ⟨args, w.heap, w'.heap, v⟩)) none old.requires := by
    unfold Selvage.Holds at hreq ⊢
    rw [← hreq]
    refine eval_congr (fun i hi => ?_) _ (before _ (by simp))
    simp only [List.getElem?_map]
    cases hi' : old.observe[i]? with
    | none => rfl
    | some o => rw [hi'] at hi; simp only [Option.map_some, Option.some.injEq]; exact read_before (by simpa using hi)
  rw [readNew, hr] at hens
  exact (h _ _ (by simp) (read _ rfl) (fun v hv => resultVal_ty hv) hreq'').2 hens

/-! ## Proving it -/

/-- The result as one more observation, `n`. -/
def lift (n : Nat) : Expr → Expr
  | .result ty => .param n ty
  | .unary o c a => .unary o c (lift n a)
  | .widen a => .widen (lift n a)
  | .widenUn a => .widenUn (lift n a)
  | .binary o c a b => .binary o c (lift n a) (lift n b)
  | .cond a b c => .cond (lift n a) (lift n b) (lift n c)
  | e => e

def withResult (vals : List Val) (r : Option Ty) (res : Option Val) : List Val :=
  vals ++ match r with
    | some ty => [res.getD (missing ty)]
    | none => []

theorem missing_ne (ty : Ty) : (missing ty).ty ≠ ty := by cases ty <;> simp [missing, Val.ty]

theorem eval_lift {vals : List Val} {r : Option Ty} {res : Option Val} (hres : ∀ v, res = some v → r = some v.ty) :
    ∀ e, reads (· < vals.length) r e = true → eval (withResult vals r res) none (lift vals.length e) = eval vals res e
  | .const _, _ => rfl
  | .param i _, e => by
    simp only [reads, decide_eq_true_eq] at e
    simp only [lift, eval, withResult, List.getElem?_append_left e]
  | .result ty, e => by
    simp only [reads, beq_iff_eq] at e
    subst e
    simp only [lift, eval, withResult, List.getElem?_append_right (Nat.le_refl _), Nat.sub_self, List.getElem?_cons_zero]
    cases res with
    | none => simp only [Option.getD_none, missing_ne, ↓reduceIte]
    | some v => simp only [Option.getD_some]
  | .unary _ _ a, e => by simp only [lift, eval, eval_lift hres a e]
  | .widen a, e => by simp only [lift, eval, eval_lift hres a e]
  | .widenUn a, e => by simp only [lift, eval, eval_lift hres a e]
  | .binary op _ a b, e => by
    simp only [reads, Bool.and_eq_true] at e
    cases op <;> simp only [lift, eval, eval_lift hres a e.1, eval_lift hres b e.2]
  | .cond a b c, e => by
    simp only [reads, Bool.and_eq_true] at e
    simp only [lift, eval, eval_lift hres a e.1.1, eval_lift hres b e.1.2, eval_lift hres c e.2]

/-- All ways in which observations can exist or not. -/
def masks : List (Ty × Bool) → List (List (Ty × Bool))
  | [] => [[]]
  | (ty, sure) :: rest => (masks rest).flatMap fun m => if sure then [(ty, true) :: m] else [(ty, true) :: m, (ty, false) :: m]

def symbols : List (Ty × Bool) → Nat → List (Ty × Option Term) × Term
  | [], _ => ([], .tt)
  | (ty, there) :: rest, n =>
    let (env, known) := symbols rest (n + 1)
    if there then match ty with
      | .bool => ((ty, some (.eq (.arg n) (.lit 1))) :: env, known)
      | .int32 => ((ty, some (.arg n)) :: env, (Term.fits32 (.arg n)).mkAnd known)
      | .int64 => ((ty, some (.arg n)) :: env, (Term.fits64 (.arg n)).mkAnd known)
      | .uint32 => ((ty, some (.uns32 (.arg n))) :: env, known)
      | .uint64 => ((ty, some (.uns64 (.arg n))) :: env, known)
    else ((ty, none) :: env, known)

def holdsTerm (env : List (Ty × Option Term)) (e : Expr) : Option Term :=
  match translate env none e with
  | some (.bool, d, v) => some (d.mkAnd v)
  | _ => none

def refineVC (new old : Contract) (mask : List (Ty × Bool)) : VC :=
  let n := old.observe.length
  let (env, known) := symbols mask 0
  match holdsTerm env (lift n old.requires), holdsTerm env (lift n new.requires), holdsTerm env (lift n new.ensures), holdsTerm env (lift n old.ensures) with
  | some oldRequires, some newRequires, some newEnsures, some oldEnsures =>
    if oldRequires = .ff then .done .tt else .assume known (.assume oldRequires (.need newRequires (.assume newEnsures (.done oldEnsures))))
  | _, _, _, _ => .fail

def types (c : Contract) : List (Ty × Bool) := c.observe.map (·.about c.params) ++ (scalarTy c.returns).toList.map (·, false)

def refineAll (new old : Contract) : List VC := (masks (types old)).map (refineVC new old)

def VC.holdAll (E : Env) : List VC → Prop
  | [] => True
  | v :: vs => v.holds E ∧ holdAll E vs

def comparable (new old : Contract) : Bool :=
  new.params == old.params && new.returns == old.returns && new.observe == old.observe && new.items.isEmpty && old.items.isEmpty &&
  [new.requires, old.requires].all (reads (fun i => (old.observe[i]?).any (·.isBefore)) none) &&
  [new.requires, old.requires, new.ensures, old.ensures].all (reads (· < old.observe.length) (scalarTy old.returns))

def toValue : Val → Value
  | .bool b => .num (.i32 (if b then 1 else 0))
  | .int32 b => .num (.i32 b)
  | .int64 b => .num (.i64 b)
  | .uint32 b => .num (.i32 b)
  | .uint64 b => .num (.i64 b)

theorem holdAll_mem {E : Env} : ∀ {l : List VC}, VC.holdAll E l → ∀ v ∈ l, v.holds E
  | _ :: _, h, _, .head _ => h.1
  | _ :: _, h, _, .tail _ m => holdAll_mem h.2 _ m

/-- For every list of observed values one of the masks describes it. -/
theorem symbols_sound {E : Env} : ∀ (tys : List (Ty × Bool)) (vals : List Val) (n : Nat), vals.length = tys.length →
    (∀ (i : Nat) (ty : Ty × Bool) (v : Val), tys[i]? = some ty → vals[i]? = some v → Observed ty v) → (∀ i : Nat, vals[i]?.map toValue = E.args[n + i]?) →
    ∃ mask ∈ masks tys, EnvRep E (symbols mask n).1 vals ∧ E.prop (symbols mask n).2
  | [], [], _, _, _, _ => ⟨[], .head _, .nil, by simp [symbols, Env.prop]⟩
  | (ty, sure) :: tys, v :: vals, n, hl, ho, ha => by
    obtain ⟨mask, hm, hrep, hk⟩ := symbols_sound (E := E) tys vals (n + 1) (by simpa using hl) (fun i ty w a b => ho (i + 1) ty w (by simpa using a) (by simpa using b))
      (fun i => by have := ha (i + 1); simpa [Nat.add_assoc, Nat.add_comm 1] using this)
    have hv : E.args[n]? = some (toValue v) := by have := ha 0; simpa using this.symm
    have hint : E.int (.arg n) = (toValue v).int := by simp [Env.int, hv]
    rcases ho 0 (ty, sure) v rfl rfl with h | ⟨hs, h⟩
    · refine ⟨(ty, true) :: mask, List.mem_flatMap.mpr ⟨mask, hm, by split <;> exact .head _⟩, ?_⟩
      cases v <;> simp only [Val.ty] at h <;> subst h <;> simp only [symbols, ↓reduceIte]
      · rename_i b
        refine ⟨.cons ⟨b, rfl, ?_⟩ hrep, hk⟩
        simp only [Env.prop, hint]; cases b <;> simp [toValue, Value.int, Env.int]
      · rename_i b
        exact ⟨.cons ⟨b, rfl, hint⟩ hrep, by rw [prop_mkAnd, prop_fits32, hint]; exact ⟨in32_toInt b, hk⟩⟩
      · rename_i b
        exact ⟨.cons ⟨b, rfl, hint⟩ hrep, by rw [prop_mkAnd, prop_fits64, hint]; exact ⟨in64_toInt b, hk⟩⟩
      · rename_i b
        refine ⟨.cons ⟨b, rfl, ?_⟩ hrep, hk⟩
        have := toNat_ofInt32 b.toInt; rw [BitVec.ofInt_toInt] at this
        rw [show E.int (.uns32 (.arg n)) = E.int (.arg n) % 4294967296 by simp only [Env.int], hint, this]; rfl
      · rename_i b
        refine ⟨.cons ⟨b, rfl, ?_⟩ hrep, hk⟩
        have := toNat_ofInt64 b.toInt; rw [BitVec.ofInt_toInt] at this
        rw [show E.int (.uns64 (.arg n)) = E.int (.arg n) % 18446744073709551616 by simp only [Env.int], hint, this]; rfl
    · refine ⟨(ty, false) :: mask, List.mem_flatMap.mpr ⟨mask, hm, by simp only at hs; subst hs; exact .tail _ (.head _)⟩, ?_⟩
      simp only [symbols]
      exact ⟨.cons (by subst h; exact missing_ne ty) hrep, hk⟩

theorem holdsTerm_sound {E : Env} {env : List (Ty × Option Term)} {vals : List Val} (h : EnvRep E env vals) {e : Expr} {t : Term}
    (ht : holdsTerm env e = some t) : Selvage.Holds vals none e ↔ E.prop t := by
  unfold holdsTerm at ht
  split at ht
  case h_2 => cases ht
  rename_i d v htr
  cases ht
  have hm := translate_sound (r := none) h (by intro ty t h; cases h) e htr
  unfold Selvage.Holds
  rw [prop_mkAnd]
  constructor
  · intro he
    have hd : E.prop d := Classical.byContradiction fun hd => by obtain ⟨x, hx⟩ := hm.2 hd; rw [he] at hx; cases hx
    obtain ⟨x, hx, b, rfl, hb⟩ := hm.1 hd
    rw [he] at hx; cases hx
    exact ⟨hd, hb.mp rfl⟩
  · rintro ⟨hd, hv⟩
    obtain ⟨x, hx, b, rfl, hb⟩ := hm.1 hd
    rw [hx, hb.mpr hv]

theorem refines_of {new old : Contract} {vcs : List VC} (hc : comparable new old = true) (hvc : refineAll new old = vcs)
    (h : ∀ E, VC.holdAll E vcs) : Refines new old := by
  simp only [comparable, Bool.and_eq_true, beq_iff_eq, List.all_eq_true, List.isEmpty_iff] at hc
  obtain ⟨⟨⟨⟨⟨⟨hp, hr⟩, ho⟩, hni⟩, hoi⟩, before⟩, bounded⟩ := hc
  refine ⟨⟨hp, hr, ho, hni, hoi, before⟩, fun vals res hlen htyped hres hreq => ?_⟩
  have lifted := fun e he => eval_lift (vals := vals) (r := scalarTy old.returns) (res := res) hres e (by rw [hlen]; exact bounded e he)
  let all := withResult vals (scalarTy old.returns) res
  let E : Env := { image := ⟨0, [], [], [], [], [], [], [], none, [], []⟩, params := [], args := all.map toValue, world := ⟨[], fun _ => .ref none⟩ }
  have hall : all.length = (types old).length := by
    simp only [all, withResult, types, List.length_append, List.length_map, hlen]; cases scalarTy old.returns <;> rfl
  obtain ⟨mask, hm, hrep, hknown⟩ := symbols_sound (E := E) (types old) all 0 hall (by
    intro i ty v hty hv
    simp only [all, withResult, types] at hty hv
    by_cases hi : i < vals.length
    · rw [List.getElem?_append_left (by simpa [← hlen] using hi)] at hty
      rw [List.getElem?_append_left hi] at hv
      rw [List.getElem?_map] at hty
      obtain ⟨o, ho', rfl⟩ := Option.map_eq_some_iff.mp hty
      exact htyped i o v ho' hv
    · rw [List.getElem?_append_right (by simpa [← hlen] using hi)] at hty
      rw [List.getElem?_append_right (by omega)] at hv
      simp only [List.length_map, ← hlen] at hty
      cases hs : scalarTy old.returns with
      | none => rw [hs] at hty; simp at hty
      | some rt =>
        rw [hs] at hty hv
        cases hk : i - vals.length with
        | succ k => rw [hk] at hty; simp at hty
        | zero =>
          rw [hk] at hty hv
          simp only [Option.toList_some, List.map_cons, List.getElem?_cons_zero, Option.some.injEq] at hty hv
          subst hty; subst hv
          cases res with
          | none => exact .inr ⟨rfl, rfl⟩
          | some v => exact .inl (by have := hres v rfl; rw [hs] at this; cases this; rfl)) (by intro i; simp [E])
  have hv := holdAll_mem (h E) (refineVC new old mask) (by rw [← hvc]; exact List.mem_map.mpr ⟨mask, hm, rfl⟩)
  have back := fun (e : Expr) (r' : Option Val) (hh : eval all none (lift vals.length e) = eval vals r' e) => (show Selvage.Holds all none (lift vals.length e) ↔ Selvage.Holds vals r' e by
    unfold Selvage.Holds; rw [hh])
  -- The precondition does not read the result.
  have noRes := fun e (he : e ∈ [new.requires, old.requires]) => eval_noResult (r := res) vals e (before e he)
  simp only [refineVC, ← hlen] at hv
  split at hv
  case h_2 => exact hv.elim
  rename_i t1 t2 t3 t4 h1 h2 h3 h4
  have e1 := (holdsTerm_sound hrep h1).symm.trans (back _ res (lifted _ (by simp)))
  have e2 := (holdsTerm_sound hrep h2).symm.trans (back _ res (lifted _ (by simp)))
  have e3 := (holdsTerm_sound hrep h3).symm.trans (back _ res (lifted _ (by simp)))
  have e4 := (holdsTerm_sound hrep h4).symm.trans (back _ res (lifted _ (by simp)))
  have hold : E.prop t1 := e1.mpr (by unfold Selvage.Holds at hreq ⊢; rw [noRes _ (by simp)]; exact hreq)
  split at hv
  · rename_i hff; rw [hff] at hold; simp [Env.prop] at hold
  · obtain ⟨hn, hrest⟩ := hv hknown hold
    exact ⟨by have := e2.mp hn; unfold Selvage.Holds at this ⊢; rw [noRes _ (by simp)] at this; exact this, fun hens => e4.mp (hrest hn (e3.mpr hens))⟩

open Lean Meta Elab Tactic in
elab "sel_comparison" : tactic => withMainContext do
  let goal ← getMainGoal
  let some (new, old) := (← whnfR (← instantiateMVars (← goal.getType))).app2? ``Refines | throwError "not a comparison of two contracts"
  let vcs := toExpr (refineAll (← readValue new) (← readValue old))
  let hvc ← byKernel (← mkEq (← mkAppM ``refineAll #[new, old]) vcs) vcs
  let compared ← byKernel (← mkEq (← mkAppM ``comparable #[new, old]) (mkConst ``true)) (mkConst ``true)
  replaceMainGoal (← goal.apply (← mkAppOptM ``refines_of #[new, old, vcs, compared, hvc]))

/-- Proves `Refines` for two contracts in normal form, as `sel_program` proves a rule. -/
macro "sel_refines" : tactic => `(tactic| (
  sel_comparison
  intro E
  simp only [VC.holdAll]
  sel_terms))

end Selvage.Program
