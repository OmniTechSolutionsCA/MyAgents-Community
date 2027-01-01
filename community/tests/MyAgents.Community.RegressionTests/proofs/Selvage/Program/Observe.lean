import Selvage.Program.Sound

/-!
# Soundness: expressions, observations and entries (ADR-05, ADR-14)

What the expressions of a rule see on the symbolic side, and what the comparison of two arrays or lists yields. Proven, not trusted.
-/

namespace Selvage.Program
open Selvage

variable {E : Env}

def OptOk (E : Env) (n : Nat) (v : Option SVal) : Prop := ∀ u, v = some u → u.Ok E n

theorem AllOk.cons {n : Nat} {v : SVal} {vs : List SVal} (h : v.Ok E n) (hs : AllOk E n vs) : AllOk E n (v :: vs) := by
  intro u hu; rcases List.mem_cons.mp hu with rfl | hu
  · exact h
  · exact hs u hu
theorem AllOk.head {n : Nat} {v : SVal} {vs : List SVal} (h : AllOk E n (v :: vs)) : v.Ok E n := h v (List.mem_cons_self ..)
theorem AllOk.tail {n : Nat} {v : SVal} {vs : List SVal} (h : AllOk E n (v :: vs)) : AllOk E n vs :=
  fun u hu => h u (List.mem_cons_of_mem _ hu)
theorem AllOk.get {n i : Nat} {v : SVal} {vs : List SVal} (h : AllOk E n vs) (hi : vs[i]? = some v) : v.Ok E n :=
  h v (List.mem_of_getElem? hi)
theorem AllOk.set {n i : Nat} {v : SVal} {vs : List SVal} (h : AllOk E n vs) (hv : v.Ok E n) : AllOk E n (vs.set i v) := by
  intro u hu; rcases List.mem_or_eq_of_mem_set hu with hu | rfl
  · exact h u hu
  · exact hv

theorem In32.wide {n : Int} (h : In32 n) : In64 n := by unfold In32 at h; unfold In64; omega

/-! ## Expressions -/

def ValRep (E : Env) : Ty → Term → Val → Prop
  | .bool, t, v => ∃ b, v = .bool b ∧ (b = true ↔ E.prop t)
  | .int32, t, v => ∃ b, v = .int32 b ∧ E.int t = b.toInt
  | .int64, t, v => ∃ b, v = .int64 b ∧ E.int t = b.toInt
  | .uint32, t, v => ∃ b, v = .uint32 b ∧ E.int t = b.toNat
  | .uint64, t, v => ∃ b, v = .uint64 b ∧ E.int t = b.toNat

def ObsRep (E : Env) : Ty × Option Term → Val → Prop
  | (ty, none), v => v.ty ≠ ty
  | (ty, some t), v => ValRep E ty t v

inductive EnvRep (E : Env) : List (Ty × Option Term) → List Val → Prop where
  | nil : EnvRep E [] []
  | cons {o v os vs} : ObsRep E o v → EnvRep E os vs → EnvRep E (o :: os) (v :: vs)

theorem ValRep.ty {ty : Ty} {t : Term} {v : Val} (h : ValRep E ty t v) : v.ty = ty := by
  cases ty <;> obtain ⟨b, rfl, _⟩ := h <;> rfl

theorem EnvRep.get {env : List (Ty × Option Term)} {vs : List Val} (h : EnvRep E env vs) {n : Nat} {o : Ty × Option Term}
    (ho : env[n]? = some o) : ∃ v, vs[n]? = some v ∧ ObsRep E o v := by
  induction h generalizing n with
  | nil => simp at ho
  | cons h _ ih => cases n with
    | zero => simp at ho; subst ho; exact ⟨_, rfl, h⟩
    | succ n => simp at ho; simpa using ih ho

/-- The value of the expression if `d` holds, an error if not. -/
def Means (E : Env) (r : Except Err Val) (ty : Ty) (d v : Term) : Prop :=
  (E.prop d → ∃ x, r = .ok x ∧ ValRep E ty v x) ∧ (¬ E.prop d → ∃ e, r = .error e)

/-- The number of a contract value, and the function that brings a number into its type. -/
def numberOf : Ty → Val → Option Int
  | .int32, .int32 b => some b.toInt
  | .int64, .int64 b => some b.toInt
  | .uint32, .uint32 b => some b.toNat
  | .uint64, .uint64 b => some b.toNat
  | _, _ => none

def fitTo : Ty → Bool → Int → Except Err Val
  | .bool, _, _ => .error .illTyped
  | .int32, c, n => fit32 c n
  | .int64, c, n => fit64 c n
  | .uint32, c, n => fitU32 c n
  | .uint64, c, n => fitU64 c n

theorem toNat_ofInt_u32 {n : Int} (h : InU32 n) : ((BitVec.ofInt 32 n).toNat : Int) = n := by
  unfold InU32 at h; rw [toNat_ofInt32]; omega
theorem toNat_ofInt_u64 {n : Int} (h : InU64 n) : ((BitVec.ofInt 64 n).toNat : Int) = n := by
  unfold InU64 at h; rw [toNat_ofInt64]; omega

theorem fit_sound {c : Bool} {ty ty' : Ty} {d t d' v : Term} (h : translate.arith c ty d t = some (ty', d', v)) :
    ty' = ty ∧ (E.prop d' → E.prop d) ∧ (E.prop d → Means E (fitTo ty c (E.int t)) ty d' v) := by
  have fits {p : Prop} {ty : Ty} {t f : Term} {x : Val} {r : Except Err Val} (hf : E.prop f ↔ p) (hx : p → r = .ok x ∧ ValRep E ty t x)
      (he : ¬ p → r = .error .overflow) : ((E.prop (d.mkAnd f) → E.prop d) ∧ (E.prop d → Means E r ty (d.mkAnd f) t)) := by
    refine ⟨fun h => ((prop_mkAnd E _ _).mp h).1, fun hd => ⟨fun h => ?_, fun h => ?_⟩⟩
    · exact ⟨x, hx (hf.mp ((prop_mkAnd E _ _).mp h).2)⟩
    · exact ⟨_, he fun hp => h ((prop_mkAnd E _ _).mpr ⟨hd, hf.mpr hp⟩)⟩
  have wraps {ty : Ty} {t : Term} {x : Val} {r : Except Err Val} (hx : r = .ok x ∧ ValRep E ty t x) :
      ((E.prop d → E.prop d) ∧ (E.prop d → Means E r ty d t)) :=
    ⟨id, fun hd => ⟨fun _ => ⟨x, hx⟩, fun h => (h hd).elim⟩⟩
  cases ty <;> simp only [translate.arith, Option.some.injEq, reduceCtorEq] at h <;> split at h <;> cases h <;>
    refine ⟨rfl, ?_⟩ <;> subst_vars
  · refine fits (prop_fits32 E t) (fun hf => ⟨?_, _, rfl, (toInt_ofInt32 hf).symm⟩) (fun hf => ?_)
    · simp only [fitTo, fit32]; rw [ite_eq_left (by unfold In32 at hf; omega)]
    · simp only [fitTo, fit32]; rw [ite_eq_right (by unfold In32 at hf; omega)]; rfl
  · refine wraps ⟨(by simp only [fitTo, fit32]; split <;> first | rfl | (rw [ite_eq_right (by assumption)])), _, rfl, ?_⟩
    have := toInt_ofInt32 (in32_wrap E t); rw [int_mkWrap32, ofInt32_wrap] at this
    rw [int_mkWrap32]; exact this.symm
  · refine fits (prop_fits64 E t) (fun hf => ⟨?_, _, rfl, (toInt_ofInt64 hf).symm⟩) (fun hf => ?_)
    · simp only [fitTo, fit64]; rw [ite_eq_left (by unfold In64 at hf; omega)]
    · simp only [fitTo, fit64]; rw [ite_eq_right (by unfold In64 at hf; omega)]; rfl
  · refine wraps ⟨(by simp only [fitTo, fit64]; split <;> first | rfl | (rw [ite_eq_right (by assumption)])), _, rfl, ?_⟩
    have := toInt_ofInt64 (in64_wrap E t); rw [int_mkWrap64, ofInt64_wrap] at this
    rw [int_mkWrap64]; exact this.symm
  · refine fits (prop_fitsU32 E t) (fun hf => ⟨?_, _, rfl, (toNat_ofInt_u32 hf).symm⟩) (fun hf => ?_)
    · simp only [fitTo, fitU32]; rw [ite_eq_left (by unfold InU32 at hf; omega)]
    · simp only [fitTo, fitU32]; rw [ite_eq_right (by unfold InU32 at hf; omega)]; rfl
  · exact wraps ⟨(by simp only [fitTo, fitU32]; split <;> first | rfl | (rw [ite_eq_right (by assumption)])), _, rfl, by rw [int_mkUns32, toNat_ofInt32]⟩
  · refine fits (prop_fitsU64 E t) (fun hf => ⟨?_, _, rfl, (toNat_ofInt_u64 hf).symm⟩) (fun hf => ?_)
    · simp only [fitTo, fitU64]; rw [ite_eq_left (by unfold InU64 at hf; omega)]
    · simp only [fitTo, fitU64]; rw [ite_eq_right (by unfold InU64 at hf; omega)]; rfl
  · exact wraps ⟨(by simp only [fitTo, fitU64]; split <;> first | rfl | (rw [ite_eq_right (by assumption)])), _, rfl, by rw [int_mkUns64, toNat_ofInt64]⟩

/-- A value that is not a truth value is a number, and it stays within 65 bits. -/
theorem ValRep.number {ty : Ty} {t : Term} {v : Val} (h : ValRep E ty t v) (hb : ty ≠ .bool) : numberOf ty v = some (E.int t) ∧ In65 (E.int t) := by
  cases ty <;> obtain ⟨b, rfl, hv⟩ := h
  · exact (hb rfl).elim
  · exact ⟨by simp [numberOf, hv], by rw [hv]; exact in65_of32 (in32_toInt b)⟩
  · exact ⟨by simp [numberOf, hv], by rw [hv]; exact in65_of64 (in64_toInt b)⟩
  · have := b.isLt; exact ⟨by simp [numberOf, hv], by rw [hv]; unfold In65; omega⟩
  · have := b.isLt; exact ⟨by simp [numberOf, hv], by rw [hv]; unfold In65; omega⟩

theorem binop_numbers {ty : Ty} {op : Op2} {c : Bool} {x y : Val} {m n : Int} (hx : numberOf ty x = some m) (hy : numberOf ty y = some n) :
    Selvage.binop op c x y = numeric op c (fitTo ty) m n := by
  cases ty <;> cases x <;> simp only [numberOf, Option.some.injEq, reduceCtorEq] at hx <;>
    cases y <;> simp only [numberOf, Option.some.injEq, reduceCtorEq] at hy <;> subst hx <;> subst hy <;> rfl

theorem Means.err {r : Except Err Val} {ty : Ty} {d v : Term} {e : Err} (h : Means E r ty d v) (hr : r = .error e) : ¬ E.prop d := by
  intro hd; obtain ⟨x, hx, _⟩ := h.1 hd; rw [hr] at hx; cases hx

theorem translate_sound {env : List (Ty × Option Term)} {vs : List Val} {result : Option (Ty × Term)} {r : Option Val}
    (he : EnvRep E env vs) (hres : ∀ ty t, result = some (ty, t) → ∃ v, r = some v ∧ ValRep E ty t v) (e : Expr) {ty : Ty}
    {d v : Term} (h : translate env result e = some (ty, d, v)) : Means E (eval vs r e) ty d v := by
  induction e generalizing ty d v with
  | const c =>
    cases c <;> simp only [translate, Option.some.injEq, Prod.mk.injEq] at h <;> obtain ⟨rfl, rfl, rfl⟩ := h <;>
      refine ⟨fun _ => ⟨_, rfl, _, rfl, ?_⟩, fun h => (h (by simp [Env.prop])).elim⟩
    · rename_i b _; cases b <;> simp [Env.prop]
    · simp [Env.int]
    · simp [Env.int]
    · simp [Env.int]
    · simp [Env.int]
  | param n t =>
    simp only [translate] at h
    split at h
    · rename_i ty' t' hn
      split at h
      · cases h; subst_vars
        obtain ⟨x, hx, hr⟩ := he.get hn
        have hr : ValRep E ty' _ x := hr
        refine ⟨fun _ => ⟨x, by simp only [eval, hx, hr.ty, ite_true], hr⟩, fun h => (h (by simp [Env.prop])).elim⟩
      · cases h
    · rename_i ty' hn
      split at h
      · cases h; subst_vars
        obtain ⟨x, hx, hr⟩ := he.get hn
        have hr : x.ty ≠ ty' := hr
        exact ⟨fun h => by simp [Env.prop] at h, fun _ => ⟨.illTyped, by simp only [eval, hx, hr, ite_false]⟩⟩
      · cases h
    · cases h
  | result t =>
    simp only [translate] at h
    split at h
    · rename_i ty' t' hn
      split at h
      · cases h; subst_vars
        obtain ⟨x, rfl, hr⟩ := hres _ _ rfl
        refine ⟨fun _ => ⟨x, by simp only [eval, hr.ty, ite_true], hr⟩, fun h => (h (by simp [Env.prop])).elim⟩
      · cases h
    · cases h
  | widen a ih =>
    simp only [translate] at h
    split at h
    · rename_i d' v' ha
      cases h
      have := ih ha
      refine ⟨fun hd => ?_, fun hd => ?_⟩
      · obtain ⟨x, hx, b, rfl, hb⟩ := this.1 hd
        refine ⟨_, by simp only [eval, hx]; rfl, _, rfl, ?_⟩
        rw [toInt_ofInt64 (In32.wide (in32_toInt b)), hb]
      · obtain ⟨e, hx⟩ := this.2 hd; exact ⟨e, by simp only [eval, hx]⟩
    · rename_i d' v' ha
      cases h
      have := ih ha
      refine ⟨fun hd => ?_, fun hd => ?_⟩
      · obtain ⟨x, hx, b, rfl, hb⟩ := this.1 hd
        refine ⟨_, by simp only [eval, hx]; rfl, _, rfl, ?_⟩
        have := b.isLt
        rw [toInt_ofInt64 (by unfold In64; omega), hb]
      · obtain ⟨e, hx⟩ := this.2 hd; exact ⟨e, by simp only [eval, hx]⟩
    · cases h
  | widenUn a ih =>
    simp only [translate] at h
    split at h
    · rename_i d' v' ha
      cases h
      have := ih ha
      refine ⟨fun hd => ?_, fun hd => ?_⟩
      · obtain ⟨x, hx, b, rfl, hb⟩ := this.1 hd
        refine ⟨_, by simp only [eval, hx]; rfl, _, rfl, ?_⟩
        have := b.isLt
        rw [toNat_ofInt_u64 (by unfold InU64; omega), hb]
      · obtain ⟨e, hx⟩ := this.2 hd; exact ⟨e, by simp only [eval, hx]⟩
    · cases h
  | unary op c a ih =>
    cases op with
    | not =>
      simp only [translate] at h
      split at h
      · rename_i d' v' ha
        cases h
        have := ih ha
        refine ⟨fun hd => ?_, fun hd => ?_⟩
        · obtain ⟨x, hx, b, rfl, hb⟩ := this.1 hd
          exact ⟨.bool (!b), by simp only [eval, hx, unop], _, rfl, by rw [prop_mkNot, ← hb]; cases b <;> simp⟩
        · obtain ⟨e, hx⟩ := this.2 hd; exact ⟨e, by simp only [eval, hx]⟩
      · cases h
    | neg =>
      simp only [translate] at h
      split at h
      · cases h
      · cases h
      · cases h
      · rename_i ty' d' v' hu1 hu2 ha
        have := ih ha
        obtain ⟨rfl, h1, h2⟩ := fit_sound (E := E) h
        by_cases hd : E.prop d'
        · obtain ⟨x, hx, hr⟩ := this.1 hd
          have h2 := h2 hd
          cases ty
          · simp [translate.arith] at h
          · obtain ⟨b, rfl, hb⟩ := hr
            simp only [int_mkSub, hb, fitTo] at h2
            simpa [eval, hx, unop, Env.int] using h2
          · obtain ⟨b, rfl, hb⟩ := hr
            simp only [int_mkSub, hb, fitTo] at h2
            simpa [eval, hx, unop, Env.int] using h2
          · exact (hu1 rfl).elim
          · exact (hu2 rfl).elim
        · obtain ⟨e, hx⟩ := this.2 hd
          exact ⟨fun h => (hd (h1 h)).elim, fun _ => ⟨e, by simp only [eval, hx]⟩⟩
  | cond c a b ihc iha ihb =>
    simp only [translate] at h
    split at h
    · rename_i dc vc ta da va tb db vb hc ha hb
      split at h
      · subst_vars; cases h
        have hc := ihc hc; have ha := iha ha; have hb := ihb hb
        by_cases hd : E.prop dc
        · obtain ⟨x, hx, t, rfl, ht⟩ := hc.1 hd
          have hval (s : Term) (u : Term) (hs : E.prop vc → s = va) (hs' : ¬ E.prop vc → s = vb) (y : Val)
              (hy : ValRep E ty s y) : ValRep E ty (if ty = .bool then Term.mkChoice vc va vb else .ite vc va vb) y := by
            have _ := u
            cases ty <;> obtain ⟨z, rfl, hz⟩ := hy <;> refine ⟨z, rfl, ?_⟩
            · by_cases h : E.prop vc
              · rw [hz, hs h]; simp [h]
              · rw [hz, hs' h]; simp [h]
            all_goals
              by_cases h : E.prop vc
              · rw [← hz, hs h]; simp [Env.int, h]
              · rw [← hz, hs' h]; simp [Env.int, h]
          cases t
          · have hv : ¬ E.prop vc := by simpa using ht
            simp only [Means, eval, hx, prop_mkAnd, prop_mkChoice, hd, hv, not_false_eq_true, true_and, false_and, false_or]
            refine ⟨fun h => ?_, hb.2⟩
            obtain ⟨y, hy, hr⟩ := hb.1 h
            exact ⟨y, hy, hval vb vb (fun h => (hv h).elim) (fun _ => rfl) y hr⟩
          · have hv : E.prop vc := by simpa using ht
            simp only [Means, eval, hx, prop_mkAnd, prop_mkChoice, hd, hv, not_true_eq_false, true_and, false_and, or_false]
            refine ⟨fun h => ?_, ha.2⟩
            obtain ⟨y, hy, hr⟩ := ha.1 h
            exact ⟨y, hy, hval va va (fun _ => rfl) (fun h => (h hv).elim) y hr⟩
        · obtain ⟨e, hx⟩ := hc.2 hd
          exact ⟨fun h => (hd ((prop_mkAnd E _ _).mp h).1).elim, fun _ => ⟨e, by simp only [eval, hx]⟩⟩
      · cases h
    · cases h
  | binary op c a b iha ihb =>
    simp only [translate] at h
    split at h
    · rename_i ta da va tb db vb ha hb
      split at h
      · subst_vars
        have ha := iha ha; have hb := ihb hb
        by_cases hda : E.prop da
        · obtain ⟨x, hx, hxr⟩ := ha.1 hda
          by_cases hdb : E.prop db
          · obtain ⟨y, hy, hyr⟩ := hb.1 hdb
            have hdd : E.prop (da.mkAnd db) := by simp [hda, hdb]
            have cmp (t : Term) (z : Bool) (ht : z = true ↔ E.prop t) (hev : eval vs r (.binary op c a b) = .ok (.bool z)) :
                Means E (eval vs r (.binary op c a b)) .bool (da.mkAnd db) t :=
              ⟨fun _ => ⟨_, hev, z, rfl, ht⟩, fun h => (h hdd).elim⟩
            cases tb
            · obtain ⟨p, rfl, hp⟩ := hxr
              obtain ⟨q, rfl, hq⟩ := hyr
              cases op <;> simp only [Option.some.injEq, Prod.mk.injEq, reduceCtorEq] at h <;> obtain ⟨rfl, rfl, rfl⟩ := h
              · refine cmp _ _ ?_ (by simp only [eval, hx, hy, Selvage.binop]; rfl)
                simp only [Env.prop, ← hp, ← hq]; cases p <;> cases q <;> simp
              · refine cmp _ _ ?_ (by simp only [eval, hx, hy, Selvage.binop]; rfl)
                simp only [Env.prop, ← hp, ← hq]; cases p <;> cases q <;> simp
              · refine ⟨fun _ => ⟨.bool (p && q), ?_, _, rfl, ?_⟩, fun h => (h (by simp [hda, hdb])).elim⟩
                · cases p <;> cases q <;> simp [eval, hx, hy]
                · simp [← hp, ← hq]
              · refine ⟨fun _ => ⟨.bool (p || q), ?_, _, rfl, ?_⟩, fun h => (h (by simp [hda, hdb])).elim⟩
                · cases p <;> cases q <;> simp [eval, hx, hy]
                · simp [← hp, ← hq]
            all_goals
              obtain ⟨hp, hpr⟩ := hxr.number (by simp)
              obtain ⟨hq, hqr⟩ := hyr.number (by simp)
              have hbin := binop_numbers (op := op) (c := c) hp hq
              have zero : E.prop (vb.mkEq (.lit 0)).mkNot ↔ E.int vb ≠ 0 := by rw [prop_mkNot, prop_mkEq]; simp [Env.int]
              have hev (h1 : op ≠ .and) (h2 : op ≠ .or) : eval vs r (.binary op c a b) = Selvage.binop op c x y := by
                cases op <;> first | exact (h1 rfl).elim | exact (h2 rfl).elim | simp only [eval, hx, hy]
              cases op <;> simp only [Option.some.injEq, Prod.mk.injEq, reduceCtorEq] at h
              · obtain ⟨rfl, _, h2⟩ := fit_sound (E := E) h
                rw [hev (by simp) (by simp), hbin]; simpa only [numeric, int_mkAdd] using h2 hdd
              · obtain ⟨rfl, _, h2⟩ := fit_sound (E := E) h
                rw [hev (by simp) (by simp), hbin]; simpa only [numeric, int_mkSub] using h2 hdd
              · obtain ⟨rfl, _, h2⟩ := fit_sound (E := E) h
                rw [hev (by simp) (by simp), hbin]; simpa only [numeric, int_mkMul] using h2 hdd
              · obtain ⟨rfl, h1, h2⟩ := fit_sound (E := E) h
                rw [hev (by simp) (by simp), hbin]
                by_cases hz : E.int vb = 0
                · exact ⟨fun h => (zero.mp ((prop_mkAnd E _ _).mp (h1 h)).2 hz).elim, fun _ => ⟨.divideByZero, by simp only [numeric, hz, ite_true]⟩⟩
                · have := h2 ((prop_mkAnd E _ _).mpr ⟨hdd, zero.mpr hz⟩)
                  simpa only [numeric, hz, ite_false, int_mkQuot] using this
              · split at h
                case h_2 => cases h
                rename_i d1 v1 hq1
                obtain ⟨rfl, h1, h2⟩ := fit_sound (E := E) h
                obtain ⟨_, h3, h4⟩ := fit_sound (E := E) hq1
                rw [hev (by simp) (by simp), hbin]
                by_cases hz : E.int vb = 0
                · exact ⟨fun h => (zero.mp ((prop_mkAnd E _ _).mp (h3 (h1 h))).2 hz).elim, fun _ => ⟨.divideByZero, by simp only [numeric, hz, ite_true]⟩⟩
                · have hm := h4 ((prop_mkAnd E _ _).mpr ⟨hdd, zero.mpr hz⟩)
                  rw [int_mkQuot] at hm
                  simp only [numeric, hz, ite_false]
                  by_cases hd1 : E.prop d1
                  · obtain ⟨z, hz', _⟩ := hm.1 hd1
                    have := h2 hd1
                    rw [int_mkRem] at this
                    simpa only [hz'] using this
                  · obtain ⟨z, hz'⟩ := hm.2 hd1
                    exact ⟨fun h => (hd1 (h1 h)).elim, fun _ => ⟨z, by simp only [hz']⟩⟩
              · obtain ⟨rfl, _, h2⟩ := fit_sound (E := E) h
                rw [hev (by simp) (by simp), hbin]; simpa only [numeric, int_mkBand E hpr hqr] using h2 hdd
              · obtain ⟨rfl, _, h2⟩ := fit_sound (E := E) h
                rw [hev (by simp) (by simp), hbin]; simpa only [numeric, int_mkBor E hpr hqr] using h2 hdd
              · obtain ⟨rfl, _, h2⟩ := fit_sound (E := E) h
                rw [hev (by simp) (by simp), hbin]; simpa only [numeric, int_mkBxor E hpr hqr] using h2 hdd
              all_goals
                obtain ⟨rfl, rfl, rfl⟩ := h
                refine cmp _ _ ?_ (by rw [hev (by simp) (by simp), hbin]; rfl)
                simp
          · obtain ⟨e, hy⟩ := hb.2 hdb
            have strict (hd : E.prop d → E.prop db) (h1 : op ≠ .and) (h2 : op ≠ .or) :
                Means E (eval vs r (.binary op c a b)) ty d v :=
              ⟨fun h => (hdb (hd h)).elim, fun _ => ⟨e, by
                cases op <;> first | exact (h1 rfl).elim | exact (h2 rfl).elim | simp only [eval, hx, hy]⟩⟩
            cases tb
            · obtain ⟨p, rfl, hp⟩ := hxr
              cases op <;> simp only [Option.some.injEq, Prod.mk.injEq, reduceCtorEq] at h <;> obtain ⟨rfl, rfl, rfl⟩ := h
              · exact strict (fun h => ((prop_mkAnd E _ _).mp h).2) (by simp) (by simp)
              · exact strict (fun h => ((prop_mkAnd E _ _).mp h).2) (by simp) (by simp)
              · cases p
                · have hv : ¬ E.prop va := by simpa using hp
                  exact ⟨fun _ => ⟨.bool false, by simp only [eval, hx], _, rfl, by simp [hv]⟩, fun h => (h (by simp [hda, hv])).elim⟩
                · have hv : E.prop va := by simpa using hp
                  exact ⟨fun h => by simp [hda, hv, hdb] at h, fun _ => ⟨e, by simp only [eval, hx, hy]⟩⟩
              · cases p
                · have hv : ¬ E.prop va := by simpa using hp
                  exact ⟨fun h => by simp [hda, hv, hdb] at h, fun _ => ⟨e, by simp only [eval, hx, hy]⟩⟩
                · have hv : E.prop va := by simpa using hp
                  exact ⟨fun _ => ⟨.bool true, by simp only [eval, hx], _, rfl, by simp [hv]⟩, fun h => (h (by simp [hda, hv])).elim⟩
            all_goals
              cases op <;> simp only [Option.some.injEq, Prod.mk.injEq, reduceCtorEq] at h
              case rem =>
                split at h
                case h_2 => cases h
                rename_i hq1
                obtain ⟨_, h1, _⟩ := fit_sound (E := E) h
                obtain ⟨_, h3, _⟩ := fit_sound (E := E) hq1
                exact strict (fun h => ((prop_mkAnd E _ _).mp ((prop_mkAnd E _ _).mp (h3 (h1 h))).1).2) (by simp) (by simp)
              case div =>
                obtain ⟨_, h1, _⟩ := fit_sound (E := E) h
                exact strict (fun h => ((prop_mkAnd E _ _).mp ((prop_mkAnd E _ _).mp (h1 h)).1).2) (by simp) (by simp)
              case add | sub | mul | bitAnd | bitOr | bitXor =>
                obtain ⟨_, h1, _⟩ := fit_sound (E := E) h
                exact strict (fun h => ((prop_mkAnd E _ _).mp (h1 h)).2) (by simp) (by simp)
              all_goals
                obtain ⟨rfl, rfl, rfl⟩ := h
                exact strict (fun h => ((prop_mkAnd E _ _).mp h).2) (by simp) (by simp)
        · obtain ⟨e, hx⟩ := ha.2 hda
          have strict (hd : E.prop d → E.prop da) : Means E (eval vs r (.binary op c a b)) ty d v :=
            ⟨fun h => (hda (hd h)).elim, fun _ => ⟨e, by cases op <;> simp only [eval, hx]⟩⟩
          cases tb <;> cases op <;> simp only [Option.some.injEq, Prod.mk.injEq, reduceCtorEq] at h
          all_goals first
            | (split at h
               · rename_i hq1
                 obtain ⟨_, h1, _⟩ := fit_sound (E := E) h
                 obtain ⟨_, h3, _⟩ := fit_sound (E := E) hq1
                 exact strict fun h => ((prop_mkAnd E _ _).mp ((prop_mkAnd E _ _).mp (h3 (h1 h))).1).1
               · cases h)
            | (obtain ⟨_, h1, _⟩ := fit_sound (E := E) h
               exact strict fun h => ((prop_mkAnd E _ _).mp ((prop_mkAnd E _ _).mp (h1 h)).1).1)
            | (obtain ⟨_, h1, _⟩ := fit_sound (E := E) h
               exact strict fun h => ((prop_mkAnd E _ _).mp (h1 h)).1)
            | (obtain ⟨rfl, rfl, rfl⟩ := h
               exact strict fun h => ((prop_mkAnd E _ _).mp h).1)
      · cases h
    · cases h

/-! ## Observations -/

section
variable {p : Program} (hi : p.image = E.image) (hE : E.world.Ok E.image)

include hi hE in
theorem deref_sound {old : Bool} (fs : List Nat) {v : SVal} {w : SWorld} {W : World} {k : Option SVal → SWorld → VC}
    (hr : Rep E w W) (hv : v.Ok E w.news.length) (h : (derefVC E.params p old v fs w k).holds E) :
    ∃ r w', w.Same w' ∧ Rep E w' W ∧ OptOk E w.news.length r ∧ (k r w').holds E ∧
      deref E.image (if old then E.world.heap else W.heap) (v.den E) fs = r.map (SVal.den E) := by
  induction fs generalizing v w with
  | nil => exact ⟨some v, w, .refl w, hr, by intro u hu; cases hu; exact hv, h, by simp [deref]⟩
  | cons f fs ih =>
    simp only [derefVC, hi] at h
    obtain ⟨r, w1, hs, hr1, h, h3⟩ := loadVC_sound hE hr hv h
    cases r with
    | none => exact ⟨none, w1, hs, hr1, (by intro u hu; cases hu), h, by simp only [h3, deref]; rfl⟩
    | some u =>
      obtain ⟨hu, a, ha, hload⟩ := h3
      obtain ⟨r, w2, hs2, hr2, hok, h, hd⟩ := ih hr1 (by rw [hs.news]; exact hu) h
      exact ⟨r, w2, hs.trans hs2, hr2, by rw [hs.news] at hok; exact hok, h, by simp only [ha, deref, hload]; exact hd⟩

/-- The view that belongs to symbolic arguments, a world and a symbolic result. -/
noncomputable def viewOf (E : Env) (args : List SVal) (W : World) (result : Option SVal) : View :=
  ⟨args.map (SVal.den E), E.world.heap, W.heap, result.map (SVal.den E)⟩

variable {args : List SVal} {result : Option SVal}

include hi hE in
theorem place_sound {q : Place} {w : SWorld} {W : World} {k : Option SVal → SWorld → VC} (hr : Rep E w W)
    (ha : AllOk E w.news.length args) (hres : OptOk E w.news.length result)
    (h : (placeVC E.params p args result q w k).holds E) :
    ∃ r w', w.Same w' ∧ Rep E w' W ∧ OptOk E w.news.length r ∧ (k r w').holds E ∧
      q.at E.image (viewOf E args W result) = r.map (SVal.den E) := by
  unfold placeVC at h
  split at h
  · rename_i start hstart
    have hok : start.Ok E w.news.length := by
      split at hstart
      · exact ha.get hstart
      · exact hres _ hstart
    have hat : (match q.root with | .arg n => (viewOf E args W result).args[n]? | .result => (viewOf E args W result).result) = some (start.den E) := by
      split at hstart <;> simp only [viewOf, *, List.getElem?_map, Option.map_some]
    split at h
    · exact h.elim
    · obtain ⟨r, w', h1, h2, h3, h4, h5⟩ := deref_sound hi hE q.fields hr hok h
      refine ⟨r, w', h1, h2, h3, h4, ?_⟩
      revert hat; unfold Place.at
      cases q.root <;> intro hat <;> simp only at hat ⊢ <;> rw [hat] <;> exact h5
  · rename_i hstart
    refine ⟨none, w, .refl w, hr, (by intro u hu; cases hu), h, ?_⟩
    have hat : (match q.root with | .arg n => (viewOf E args W result).args[n]? | .result => (viewOf E args W result).result) = none := by
      split at hstart <;> simp only [viewOf, *, List.getElem?_map, Option.map_none]
    revert hat; unfold Place.at
    cases q.root <;> intro hat <;> simp only at hat ⊢ <;> rw [hat] <;> rfl

theorem valueTerm_sound {n : Nat} {ty : Ty} {v : SVal} {t : Term} (hv : v.Ok E n) (h : valueTerm ty v = some t) :
    ∃ x, toVal ty (v.den E) = some x ∧ ValRep E ty t x := by
  unfold valueTerm at h
  split at h
  · rename_i u
    rcases asFlag_int E h with ⟨h1, h2⟩ | ⟨h1, h2⟩
    · exact ⟨.bool true, by simp [SVal.den, toVal, h2], _, rfl, by simp [h1]⟩
    · exact ⟨.bool false, by simp [SVal.den, toVal, h2], _, rfl, by simp [h1]⟩
  · cases h; exact ⟨_, rfl, _, rfl, (toInt_ofInt32 hv).symm⟩
  · cases h; exact ⟨_, rfl, _, rfl, (toInt_ofInt64 hv).symm⟩
  · cases h; exact ⟨_, rfl, _, rfl, by rw [int_mkUns32, toNat_ofInt32]⟩
  · cases h; exact ⟨_, rfl, _, rfl, by rw [int_mkUns64, toNat_ofInt64]⟩
  · cases h

theorem missing_ty (ty : Ty) : (missing ty).ty ≠ ty := by cases ty <;> simp [missing]

include hi hE in
theorem observe_sound {o : Observation} {w : SWorld} {W : World} {k : Ty × Option Term → SWorld → VC} (hr : Rep E w W)
    (ha : AllOk E w.news.length args) (hres : OptOk E w.news.length result)
    (h : (observeVC E.params p args result w k o).holds E) :
    ∃ t w', w.Same w' ∧ Rep E w' W ∧ (k t w').holds E ∧ ObsRep E t (o.read E.image (viewOf E args W result)) := by
  cases o with
  | value q ty =>
    simp only [observeVC] at h
    obtain ⟨r, w', h1, h2, h3, h, h5⟩ := place_sound hi hE hr ha hres h
    simp only [Observation.read, h5]
    cases r with
    | none => exact ⟨_, w', h1, h2, h, missing_ty ty⟩
    | some v =>
      simp only at h
      split at h
      · rename_i t ht
        obtain ⟨x, hx, hxr⟩ := valueTerm_sound (h3 v rfl) ht
        exact ⟨_, w', h1, h2, h, by simpa [hx, ObsRep] using hxr⟩
      · exact h.elim
  | isNull q =>
    simp only [observeVC] at h
    obtain ⟨r, w', h1, h2, h3, h, h5⟩ := place_sound hi hE hr ha hres h
    simp only [Observation.read, h5]
    cases r with
    | none => exact ⟨_, w', h1, h2, h, missing_ty .bool⟩
    | some v =>
      simp only at h
      split at h
      · rename_i t ht
        obtain ⟨a, b, hv, hb, hab⟩ := same_sound (h3 v rfl) (n := w.news.length) (u := .null) trivial ht
        simp only [SVal.den, Value.ref.injEq] at hb; subst hb
        exact ⟨_, w', h1, h2, h, by simp only [Option.map_some, hv]; exact ⟨_, rfl, by rw [← hab]; cases a <;> simp⟩⟩
      · exact h.elim
  | same q q' =>
    simp only [observeVC] at h
    obtain ⟨r, w', h1, h2, h3, h, h5⟩ := place_sound hi hE hr ha hres h
    obtain ⟨r', w2, h1', h2', h3', h, h5'⟩ := place_sound hi hE h2 (by rw [h1.news]; exact ha) (by rw [h1.news]; exact hres) h
    rw [h1.news] at h3'
    simp only [Observation.read, h5, h5']
    split at h
    · rename_i v u _
      split at h
      · rename_i t ht
        obtain ⟨a, b, hv, hb, hab⟩ := same_sound (h3 v rfl) (h3' u rfl) ht
        exact ⟨_, w2, h1.trans h1', h2', h, by simp only [Option.map_some, hv, hb]; exact ⟨_, rfl, by simp [hab]⟩⟩
      · exact h.elim
    · split at h
      · exact ⟨_, w2, h1.trans h1', h2', h, by simp only [Option.map_none]; exact missing_ty .bool⟩
      · exact h.elim
    · refine ⟨_, w2, h1.trans h1', h2', h, ?_⟩
      simp only [Option.map_none]
      split
      · simp_all
      · exact missing_ty .bool

include hi hE in
theorem observeAll_sound {os : List Observation} {w : SWorld} {W : World} {k : List (Ty × Option Term) → SWorld → VC}
    (hr : Rep E w W) (ha : AllOk E w.news.length args) (hres : OptOk E w.news.length result)
    (h : (observeAll E.params p args result os w k).holds E) :
    ∃ ts w', w.Same w' ∧ Rep E w' W ∧ (k ts w').holds E ∧
      EnvRep E ts (os.map (·.read E.image (viewOf E args W result))) := by
  induction os generalizing w k with
  | nil => exact ⟨[], w, .refl w, hr, h, .nil⟩
  | cons o os ih =>
    simp only [observeAll] at h
    obtain ⟨t, w1, h1, h2, h, h4⟩ := observe_sound hi hE hr ha hres h
    obtain ⟨ts, w2, h1', h2', h, h4'⟩ := ih h2 (by rw [h1.news]; exact ha) (by rw [h1.news]; exact hres) h
    exact ⟨t :: ts, w2, h1.trans h1', h2', h, .cons h4 h4'⟩
end

/-! ## Entries -/

theorem items_eq {a : Nat} {k : Kind} {vs : List Value} {r : Option Nat} (hr : r = some a) {b : Bool} (h : E.world.heap[a]? = some (.items b k vs)) :
    E.items r = vs := by subst hr; simp only [Env.items, h]

/-- An entry is what its type says. -/
theorem itemValue_sound (hE : E.world.Ok E.image) {l : Loc} {a : Nat} {b : Bool} {k : Kind} {vs : List Value} {v : SVal} {known : Term}
    (hl : E.loc l = some a) (hk : locItems E.image E.params l = some (b, k)) (ha : E.world.heap[a]? = some (.items b k vs))
    (hi : E.index < vs.length) (h : itemValue l k = some (v, known)) :
    vs[E.index]? = some (v.den E) ∧ (∀ n, v.Ok E n) ∧ E.prop known := by
  have hget : vs[E.index]? = some vs[E.index] := List.getElem?_eq_getElem hi
  have hkind := (hE.arrays a b k vs ha).2 _ (List.getElem_mem hi)
  have hit : (E.items (E.loc l))[E.index]? = some vs[E.index] := by rw [items_eq hl ha, hget]
  generalize vs[E.index] = x at hget hkind hit
  cases k <;> simp only [itemValue, Option.some.injEq, Prod.mk.injEq, reduceCtorEq] at h <;> obtain ⟨rfl, rfl⟩ := h
  · obtain ⟨n, rfl⟩ := hkind
    have hr : E.int (.item l) = n.toInt := by simp only [Env.int, hit, Option.map_some, Option.getD_some, Value.int]
    have hr' : In32 (E.int (.item l)) := by rw [hr]; exact in32_toInt n
    exact ⟨by rw [hget, den_i32 hr], fun _ => hr', by simpa using hr'⟩
  · obtain ⟨n, rfl⟩ := hkind
    have hr : E.int (.item l) = n.toInt := by simp only [Env.int, hit, Option.map_some, Option.getD_some, Value.int]
    have hr' : In64 (E.int (.item l)) := by rw [hr]; exact in64_toInt n
    exact ⟨by rw [hget, den_i64 hr], fun _ => hr', by simpa using hr'⟩
  · obtain ⟨r, rfl, href⟩ := hkind
    have hloc : E.loc (.item l) = r := by simp only [Env.loc, hit, Option.map_some, Value.address, Option.join_some]
    refine ⟨by rw [hget]; simp only [SVal.den, hloc], fun _ => ⟨?_, ?_⟩, ?_⟩
    · simp only [locClass, hk, hloc]; exact href
    · intro b k h; cases h
    · simp only [Env.prop, Env.int, hloc]; cases r <;> simp [number] <;> omega

/-! ## The position changes, the start does not -/


section
variable (E : Env) (i : Nat) (junk : Nat → Value)

theorem loc_fixed {l : Loc} (h : l.fixed = true) : (E.at i junk).loc l = E.loc l := by
  induction l with
  | arg n => rfl
  | field l f ih => simp only [Env.loc, Env.slot, ih h]; rfl
  | static t => rfl
  | target t => rfl
  | item l => cases h

theorem term_fixed (t : Term) (h : t.fixed = true) : (E.at i junk).int t = E.int t ∧ ((E.at i junk).prop t ↔ E.prop t) := by
  induction t with
  | field l f => exact ⟨by simp only [Env.int, Env.slot, loc_fixed E i junk h]; rfl, by simp [Env.prop]⟩
  | addr l => exact ⟨by simp only [Env.int, loc_fixed E i junk h], by simp [Env.prop]⟩
  | len l => exact ⟨by simp only [Env.int, Env.items, loc_fixed E i junk h]; rfl, by simp [Env.prop]⟩
  | index | item | tally | count => cases h
  | same => exact ⟨by simp only [Env.int]; rfl, by simp [Env.prop]⟩
  | lit | arg | tt | ff => constructor <;> simp [Env.int, Env.prop, Env.at]
  | flag a ih =>
    have := (ih h).2
    refine ⟨?_, by simp [Env.prop]⟩
    by_cases hp : E.prop a
    · simp [Env.int, hp, this.mpr hp]
    · simp [Env.int, hp, mt this.mp hp]
  | wrap32 a ih | wrap64 a ih | uns32 a ih | uns64 a ih | not a ih | div a _ ih | mod a _ ih =>
    have := ih h; constructor <;> simp [Env.int, Env.prop, this]
  | add a b iha ihb | sub a b iha ihb | mul a b iha ihb | eq a b iha ihb | lt a b iha ihb | le a b iha ihb | iff a b iha ihb
  | and a b iha ihb | or a b iha ihb | quot a b iha ihb | band a b iha ihb =>
    simp only [Term.fixed, Bool.and_eq_true] at h
    have h1 := iha h.1; have h2 := ihb h.2; constructor <;> simp [Env.int, Env.prop, h1, h2]
  | ite a b c iha ihb ihc =>
    simp only [Term.fixed, Bool.and_eq_true] at h
    have h1 := iha h.1.1; have h2 := ihb h.1.2; have h3 := ihc h.2
    refine ⟨?_, by simp [Env.prop]⟩
    by_cases hp : E.prop a
    · simp [Env.int, hp, h1.2.mpr hp, h2]
    · simp [Env.int, hp, mt h1.2.mp hp, h3]

theorem sval_fixed {v : SVal} (h : v.fixed = true) (n m : Nat) : v.den (E.at i junk) = v.den E ∧ (v.Ok E n → v.Ok (E.at i junk) m) := by
  cases v <;> simp only [SVal.fixed, reduceCtorEq] at h
  · have := (term_fixed E i junk _ h).1; exact ⟨by simp only [SVal.den, this], by simp only [SVal.Ok, this]; exact id⟩
  · have := (term_fixed E i junk _ h).1; exact ⟨by simp only [SVal.den, this], by simp only [SVal.Ok, this]; exact id⟩
  · exact ⟨rfl, fun _ => trivial⟩
  · have := loc_fixed E i junk h
    exact ⟨by simp only [SVal.den, this], by simp only [SVal.Ok, Env.Knows, this]; exact id⟩
end


/-! ## The world at another position -/

theorem sval_steady {v : SVal} (h : v.steady = true) (i : Nat) (junk : Nat → Value) (n : Nat) :
    v.den (E.at i junk) = v.den E ∧ (v.Ok E n → v.Ok (E.at i junk) n) := by
  cases v with
  | new m => exact ⟨rfl, id⟩
  | code m => exact ⟨rfl, id⟩
  | _ => exact sval_fixed E i junk (by simpa only [SVal.steady] using h) n n

theorem rep_at {w : SWorld} {W : World} (hs : w.steady = true) (hr : Rep E w W) (i : Nat) (junk : Nat → Value) :
    Rep (E.at i junk) { w with path := [] } W := by
  simp only [SWorld.steady, Bool.and_eq_true, List.isEmpty_iff, List.all_eq_true] at hs
  obtain ⟨⟨h1, h2⟩, h3⟩ := hs
  exact {
    size := hr.size
    old := fun a exact types values h => by
      obtain ⟨values', h4, h5⟩ := hr.old a exact types values h
      exact ⟨values', h4, fun f => by have := h5 f; simp only [h1, applyWrites] at this ⊢; exact this⟩
    delegates := hr.delegates
    arrays := hr.arrays
    iterators := hr.iterators
    comparers := hr.comparers
    news := fun n o hn => by
      obtain ⟨O, hO, ho⟩ := hr.news n o hn
      refine ⟨O, hO, ?_⟩
      have hst := h2 o (List.mem_of_getElem? hn)
      cases o with
      | inst c fields =>
        obtain ⟨values, rfl, hv⟩ := ho
        refine ⟨values, rfl, fun f fd hf => ?_⟩
        rw [hv f fd hf]
        cases ha : assoc fields f with
        | none => simp only [Option.getD_none, den_szero]
        | some u =>
          simp only [SObj.steady, List.all_eq_true] at hst
          exact (sval_steady (hst _ (assoc_mem ha)) i junk 0).1.symm
      | delegate t m | comparer t m => simp only [SObj.Rep] at ho ⊢; rw [ho, (sval_steady hst i junk 0).1]
    statics := fun t => by
      rw [hr.statics t]
      cases ha : assoc w.statics t with
      | none => rfl
      | some u => exact (sval_steady (h3 _ (assoc_mem ha)) i junk 0).1.symm
    newsOk := fun o ho => by
      have hst := h2 o ho
      have hok := hr.newsOk o ho
      cases o with
      | inst c fields =>
        simp only [SObj.steady, List.all_eq_true] at hst
        exact fun e he => (sval_steady (hst e he) i junk _).2 (hok e he)
      | delegate t m | comparer t m =>
        refine ⟨(sval_steady hst i junk _).2 hok.1, fun l hl => ?_⟩
        subst hl; rw [loc_fixed E i junk hst]; exact hok.2 l rfl
    writesOk := by simp only [h1]; intro e he; cases he
    staticsOk := fun e he => (sval_steady (h3 e he) i junk _).2 (hr.staticsOk e he)
    path := by intro e he; cases he
    rule := hr.rule }

/-! ## A later heap without changes -/

/-- The value names nothing, or an object from before the call. -/
def Env.Known (E : Env) (v : Value) : Prop := ∀ a, v = .ref (some a) → a < E.world.heap.length

theorem known_of_kind {k : Kind} {v : Value} (h : HasKind E.image E.world.heap k v) (hk : k ≠ .other) : E.Known v := by
  intro a ha; subst ha
  cases k with
  | bool => rcases h with h | h <;> cases h
  | int32 | int64 => obtain ⟨b, h⟩ := h; cases h
  | num t => obtain ⟨b, h, _⟩ := h; cases h
  | ref c => obtain ⟨r, h, hr⟩ := h; cases h; obtain ⟨o, ho, _⟩ := hr a rfl; exact (List.getElem?_eq_some_iff.mp ho).1
  | items l e => obtain ⟨r, h, hr⟩ := h; cases h; obtain ⟨o, ho⟩ := hr a rfl; exact (List.getElem?_eq_some_iff.mp ho).1
  | other => exact (hk rfl).elim

section
variable (hE : E.world.Ok E.image) {w : SWorld} {W : World} (hr : Rep E w W) (hw : w.writes = [])

include hr hw in
theorem load_later {a : Nat} (ha : a < E.world.heap.length) (f : Nat) : E.image.load W.heap a f = E.image.load E.world.heap a f := by
  have hget : E.world.heap[a]? = some E.world.heap[a] := List.getElem?_eq_getElem ha
  generalize E.world.heap[a] = o at hget
  unfold Image.load
  cases o with
  | inst exact types values =>
    obtain ⟨values', h1, h2⟩ := hr.old a _ _ _ hget
    have := h2 f; rw [hw] at this; simp only [applyWrites] at this
    simp only [h1, hget]
    cases E.image.field f with
    | none => rfl
    | some fd => simp only [this]
  | delegate t m => rw [hr.delegates a t m hget, hget]
  | items l k vs => rw [hr.arrays a l k vs hget, hget]
  | reverseIterator xs => rw [hr.iterators a xs hget, hget]
  | comparer t m => rw [hr.comparers a t m hget, hget]

include hE in
theorem load_known {a f : Nat} {v : Value} (hf : (E.image.field f).all (·.kind != .other) = true)
    (h : E.image.load E.world.heap a f = some v) : E.Known v := by
  unfold Image.load at h
  split at h
  · rename_i fd _ types fields h1 h2
    split at h
    · cases h
      obtain ⟨hm, ht⟩ := field_mem h1
      have := hE.fields a _ _ _ h2 fd hm
      rw [ht] at this
      rw [h1] at hf
      exact known_of_kind this (by simpa using hf)
    · cases h
  · cases h

include hE hr hw in
theorem deref_later : ∀ (fs : List Nat) {v : Value}, E.Known v → (fs.all fun f => (E.image.field f).all (·.kind != .other)) = true →
    deref E.image W.heap v fs = deref E.image E.world.heap v fs
  | [], _, _, _ => by simp [deref]
  | f :: fs, v, hv, hp => by
    simp only [List.all_cons, Bool.and_eq_true] at hp
    unfold deref
    split
    · rfl
    · rename_i a f' fs' e; cases e
      rw [load_later hr hw (hv a rfl)]
      cases hl : E.image.load E.world.heap a f with
      | none => rfl
      | some u => exact deref_later fs (load_known hE hp.1 hl) hp.2
    · rfl

/-- Whether two entries of the start are the same. -/
def Env.entries (E : Env) (it : Items) (x y : Value) : Bool := it.entries E.image ⟨[], E.world.heap, E.world.heap, none⟩ x y

include hE hr hw in
theorem entries_later {it : Items} (hp : it.plain E.image = true) {x y : Value} (hx : E.Known x) (hy : E.Known y) (args : List Value)
    (r : Option Value) : it.entries E.image ⟨args, E.world.heap, W.heap, r⟩ x y = E.entries it x y := by
  have at_ (q : Place) (hq : q.plain E.image = true) :
      q.at E.image ⟨[x, y], E.world.heap, W.heap, none⟩ = q.at E.image ⟨[x, y], E.world.heap, E.world.heap, none⟩ := by
    unfold Place.at
    cases q.root with
    | result => rfl
    | arg n =>
      simp only
      split
      · rename_i start hs
        have hk : E.Known start := by
          rcases n with _ | _ | n
          · simp at hs; subst hs; exact hx
          · simp at hs; subst hs; exact hy
          · simp at hs
        cases q.old with
        | true => rfl
        | false => simp only [Bool.false_eq_true, ite_false]; exact deref_later hE hr hw q.fields hk hq
      · rfl
  have hmap : it.observe.map (·.read E.image ⟨[x, y], E.world.heap, W.heap, none⟩) =
      it.observe.map (·.read E.image ⟨[x, y], E.world.heap, E.world.heap, none⟩) := by
    apply List.map_congr_left
    intro o ho
    have hp := List.all_eq_true.mp hp o ho
    cases o with
    | value q ty => simp only [Observation.read, at_ q hp]
    | isNull q => simp only [Observation.read, at_ q hp]
    | same q r =>
      simp only [Observation.plain, Bool.and_eq_true] at hp
      simp only [Observation.read, at_ q hp.1, at_ r hp.2]
  simp only [Env.entries, Items.entries, hmap]
end

/-! ## The comparison -/

theorem pure_world {w : SWorld} {W : World} (hr : Rep E w W) (h : w.pure = true) : W = E.world := by
  simp only [SWorld.pure, Bool.and_eq_true, List.isEmpty_iff] at h
  obtain ⟨⟨h1, h2⟩, h3⟩ := h
  have hs : W.statics = E.world.statics := by funext t; rw [hr.statics t, h3]; rfl
  have hh : W.heap = E.world.heap := by
    apply List.ext_getElem?
    intro a
    cases ha : E.world.heap[a]? with
    | none =>
      have := hr.size; rw [h1] at this
      have := List.getElem?_eq_none_iff.mp ha
      exact List.getElem?_eq_none_iff.mpr (by simp at *; omega)
    | some o => cases o with
      | inst exact types values =>
        obtain ⟨values', h4, h5⟩ := hr.old a _ _ _ ha
        rw [h4]; congr 2; funext f; rw [h5 f, h2]; rfl
      | delegate t m => exact hr.delegates a t m ha
      | items b k vs => exact hr.arrays a b k vs ha
      | reverseIterator xs => exact hr.iterators a xs ha
      | comparer t m => exact hr.comparers a t m ha
  cases W; cases hw : E.world; simp_all

/-- What has to hold of the two entries at one position. -/
def Env.matched (E : Env) (it : Items) (xs ys : List Value) (x y : Value) : Bool :=
  if it.anyOrder then xs.countP (E.entries it · x) == ys.countP (E.entries it · x) else E.entries it x y

/-- What the comparison yields on the start. -/
def Env.compares (E : Env) (it : Items) (a b : Nat) : Bool :=
  match E.loc (.arg a), E.loc (.arg b) with
  | none, none => true
  | some _, some _ => (E.items (E.loc (.arg a))).length == (E.items (E.loc (.arg b))).length &&
      ((E.items (E.loc (.arg a))).zip (E.items (E.loc (.arg b)))).all fun e =>
        E.matched it (E.items (E.loc (.arg a))) (E.items (E.loc (.arg b))) e.1 e.2
  | _, _ => false

/-- The method counts: for a list and a value it returns how many entries are the same as the value, and changes nothing. -/
def Counts (p : Program) (W : World) (equal : Value → Value → Bool) (t : Nat) : Prop :=
  ∀ m b k kx, p.image.method t = some m → m.params = [.items b k, kx] → ∀ r ys x, W.heap[r]? = some (.items b k ys) →
    HasKind p.image W.heap kx x → ∃ f n, enter p t [.ref (some r), x] = some f ∧
      run p n f W = .returned (some (.num (.i32 (.ofNat 32 (ys.countP (equal · x)))))) W

/-- What a run may use about the comparison it decides. -/
def Env.RuleOk (E : Env) (p : Program) : Prop :=
  ∀ r, E.rule = some r → E.same = E.compares r.items r.left r.right ∧ E.Knows (.arg r.left) ∧ E.equal = E.entries r.items ∧
    ∀ t ∈ r.counters, Counts p E.world E.equal t

theorem Env.RuleOk.at {p : Program} (h : E.RuleOk p) (i : Nat) (junk : Nat → Value) : (E.at i junk).RuleOk p := h

section
variable {p : Program} (hi : p.image = E.image) (hE : E.world.Ok E.image)

include hi hE in
theorem sameVC_sound {it : Items} {x y : SVal} {w : SWorld} {W : World} {k : Term → SWorld → VC} (hr : Rep E w W)
    (hok : AllOk E w.news.length [x, y]) (h : (sameVC E.params p it x y w k).holds E) :
    ∃ t w', w.Same w' ∧ Rep E w' W ∧ (k t w').holds E ∧
      (E.prop t ↔ it.entries E.image ⟨[], E.world.heap, W.heap, none⟩ (x.den E) (y.den E) = true) := by
  unfold sameVC at h
  obtain ⟨env, w', h1, h2, h, henv⟩ := observeAll_sound hi hE (result := none) hr hok (by intro u hu; cases hu) h
  split at h
  case h_2 => exact h.elim
  rename_i d v htr
  refine ⟨_, w', h1, h2, h, ?_⟩
  have hm := translate_sound (r := none) henv (by intro ty t h; cases h) it.same htr
  simp only [Items.entries]
  simp only [viewOf, List.map_cons, List.map_nil, Option.map_none] at hm
  rw [prop_mkAnd]
  by_cases hd : E.prop d
  · obtain ⟨z, hz, q, rfl, hq⟩ := hm.1 hd
    rw [hz]; simp [hd, hq]
  · obtain ⟨e, he⟩ := hm.2 hd
    rw [he]; simp [hd]

include hi hE in
theorem entriesVC_sound {it : Items} {la lb : Loc} {w : SWorld} {W : World} {k : SVal → SVal → Term → SWorld → VC} (hr : Rep E w W)
    (hka : E.Knows la) (hkb : E.Knows lb)
    (ha : E.index < (E.items (E.loc la)).length) (hb : E.index < (E.items (E.loc lb)).length)
    (h : (entriesVC E.params p it la lb w k).holds E) :
    ∃ x y t w', (E.items (E.loc la))[E.index]? = some (x.den E) ∧ (E.items (E.loc lb))[E.index]? = some (y.den E) ∧
      (∀ n, x.Ok E n) ∧ (∀ n, y.Ok E n) ∧
      (E.prop t ↔ it.entries E.image ⟨[], E.world.heap, W.heap, none⟩ (x.den E) (y.den E) = true) ∧
      w.Same w' ∧ Rep E w' W ∧ (k x y t w').holds E := by
  unfold entriesVC at h
  rw [hi] at h
  split at h
  case h_2 => exact h.elim
  rename_i ba ka bb kb hla hlb
  split at h
  case h_2 => exact h.elim
  rename_i x hx y hy hvx hvy
  obtain ⟨ra, hra⟩ : ∃ r, E.loc la = some r := by
    cases hq : E.loc la with
    | none => rw [hq] at ha; simp [Env.items] at ha
    | some r => exact ⟨r, rfl⟩
  obtain ⟨rb, hrb⟩ : ∃ r, E.loc lb = some r := by
    cases hq : E.loc lb with
    | none => rw [hq] at hb; simp [Env.items] at hb
    | some r => exact ⟨r, rfl⟩
  obtain ⟨xs, hxs⟩ := hka.2 ba ka hla ra hra
  obtain ⟨ys, hys⟩ := hkb.2 bb kb hlb rb hrb
  rw [items_eq hra hxs] at ha; rw [items_eq hrb hys] at hb
  obtain ⟨gx, okx, knx⟩ := itemValue_sound hE hra hla hxs ha hvx
  obtain ⟨gy, oky, kny⟩ := itemValue_sound hE hrb hlb hys hb hvy
  obtain ⟨t, w', h1, h2, h3, h4⟩ := sameVC_sound hi hE hr (AllOk.cons (okx _) (AllOk.cons (oky _) (by intro v hv; cases hv))) (h knx kny)
  exact ⟨x, y, t, w', by rw [items_eq hra hxs]; exact gx, by rw [items_eq hrb hys]; exact gy, okx, oky, h4, h1, h2, h3⟩

/-- The entries of an array or a list from before the call fit its type. -/
theorem entry_known (hE : E.world.Ok E.image) {l : Loc} (hk : E.Knows l) {b : Bool} {k : Kind} (hl : locItems E.image E.params l = some (b, k))
    (hko : k ≠ .other) {x : Value} (hx : x ∈ E.items (E.loc l)) : E.Known x := by
  cases hq : E.loc l with
  | none => rw [hq] at hx; simp [Env.items] at hx
  | some r =>
    obtain ⟨xs, hxs⟩ := hk.2 b k hl r hq
    rw [items_eq hq hxs] at hx
    exact known_of_kind ((hE.arrays r b k xs hxs).2 x hx) hko
end

end Selvage.Program
