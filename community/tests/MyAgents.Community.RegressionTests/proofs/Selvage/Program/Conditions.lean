import Selvage.Program.Correct

/-!
# Soundness: from the conditions to the obligation (ADR-05)

`obligation` is the theorem every generated proof about a program uses. Proven, not trusted.
-/

namespace Selvage.Program
open Selvage

variable {E : Env}

theorem scalar_sound {n : Nat} {k : Option Kind} {r : Option SVal} {t : Option (Ty × Term)} (hr : OptOk E n r)
    (h : scalarResult k r = some t) (ty : Ty) (u : Term) (ht : t = some (ty, u)) :
    ∃ v, resultVal k (r.map (SVal.den E)) = some v ∧ ValRep E ty u v := by
  unfold scalarResult at h
  split at h
  case h_5 => cases h; cases ht
  all_goals
    rename_i v
    subst ht
    simp only [Option.map_eq_some_iff, Option.some.injEq, Prod.mk.injEq] at h
    obtain ⟨a, ha, rfl, rfl⟩ := h
    exact valueTerm_sound (hr v rfl) ha

/-! ## The start -/

theorem start_sound (hA : ArgsOk E.image E.world.heap E.params E.args) {vs : List SVal} {known : Term}
    (h : start E.params 0 = some (vs, known)) :
    E.prop known ∧ vs.map (SVal.den E) = E.args ∧ ∀ n, AllOk E n vs := by
  have main : ∀ (ks : List Kind) (as : List Value) (n : Nat) (vs : List SVal) (known : Term),
      ArgsOk E.image E.world.heap ks as → (∀ i, ks[i]? = E.params[n + i]?) → (∀ i, as[i]? = E.args[n + i]?) →
      start ks n = some (vs, known) → E.prop known ∧ vs.map (SVal.den E) = as ∧ ∀ m, AllOk E m vs := by
    intro ks as n vs known hA
    induction hA generalizing n vs known with
    | nil => intro _ _ h; cases h; exact ⟨by simp [Env.prop], rfl, fun _ => by intro v hv; cases hv⟩
    | @cons k v ks as hk _ ih =>
      intro hp ha h
      simp only [start] at h
      split at h
      · cases h
      rename_i vs' known' hrest
      obtain ⟨h1, h2, h3⟩ := ih (n + 1) vs' known' (fun i => by have := hp (i + 1); simpa [Nat.add_assoc, Nat.add_comm 1] using this)
        (fun i => by have := ha (i + 1); simpa [Nat.add_assoc, Nat.add_comm 1] using this) hrest
      have hv : E.args[n]? = some v := by have := ha 0; simpa using this.symm
      have hkind : E.params[n]? = some k := by have := hp 0; simpa using this.symm
      have hint : E.int (.arg n) = v.int := by simp [Env.int, hv]
      split at h <;> cases h
      · have hr : E.int (.arg n) = 0 ∨ E.int (.arg n) = 1 := by
          rw [hint]; rcases hk with rfl | rfl <;> simp [Value.int]
        have e0 : E.int (.lit 0) = 0 := by simp [Env.int]
        have e1 : E.int (.lit 1) = 1 := by simp [Env.int]
        refine ⟨by rw [prop_mkAnd]; exact ⟨by simp only [Env.prop, e0, e1]; omega, h1⟩, ?_, fun m => AllOk.cons ?_ (h3 m)⟩
        · simp only [List.map_cons, h2, List.cons.injEq, and_true]
          simp only [SVal.den, Env.int, Env.prop, hv]
          rcases hk with rfl | rfl <;> simp [Value.int]
        · simp only [SVal.Ok, Env.int]; split <;> simp [In32]
      · obtain ⟨b, rfl⟩ := hk
        have hr : In32 (E.int (.arg n)) := by rw [hint]; exact in32_toInt b
        exact ⟨by rw [prop_mkAnd, prop_fits32]; exact ⟨hr, h1⟩, by simp only [List.map_cons, h2, den_i32 hint],
          fun m => AllOk.cons hr (h3 m)⟩
      · obtain ⟨b, rfl⟩ := hk
        have hr : In64 (E.int (.arg n)) := by rw [hint]; exact in64_toInt b
        exact ⟨by rw [prop_mkAnd, prop_fits64]; exact ⟨hr, h1⟩, by simp only [List.map_cons, h2, den_i64 hint],
          fun m => AllOk.cons hr (h3 m)⟩
      · obtain ⟨b, rfl, hw, hlo, hhi⟩ := hk
        rename_i t
        have hr : E.int (.arg n) = signed b := by rw [hint]; cases b <;> rfl
        refine ⟨by rw [prop_mkAnd, prop_between, hr]; exact ⟨⟨hlo, hhi⟩, h1⟩, ?_⟩
        cases b with
        | i32 b =>
          have hw : t.wide = false := hw.symm
          simp only [hw, Bool.false_eq_true, ite_false]
          exact ⟨by simp only [List.map_cons, h2, den_i32 hr], fun m => AllOk.cons (by simp only [SVal.Ok, hr]; exact in32_toInt b) (h3 m)⟩
        | i64 b =>
          have hw : t.wide = true := hw.symm
          simp only [hw, ite_true]
          exact ⟨by simp only [List.map_cons, h2, den_i64 hr], fun m => AllOk.cons (by simp only [SVal.Ok, hr]; exact in64_toInt b) (h3 m)⟩
      · obtain ⟨r, rfl, href⟩ := hk
        have hl : E.loc (.arg n) = r := by simp [Env.loc, hv, Value.address]
        refine ⟨?_, by simp only [List.map_cons, h2, SVal.den, hl], fun m => AllOk.cons ?_ (h3 m)⟩
        · rw [prop_mkAnd]; refine ⟨?_, h1⟩
          simp only [Env.prop, Env.int, hl]; cases r <;> simp [number] <;> omega
        · simp only [SVal.Ok, Env.Knows, locClass, hkind, hl]
          exact ⟨href, by intro b k h; simp only [locItems, hkind] at h; cases h⟩
      · obtain ⟨r, rfl, harr⟩ := hk
        have hl : E.loc (.arg n) = r := by simp [Env.loc, hv, Value.address]
        refine ⟨?_, by simp only [List.map_cons, h2, SVal.den, hl], fun m => AllOk.cons ?_ (h3 m)⟩
        · rw [prop_mkAnd]; refine ⟨?_, h1⟩
          simp only [Env.prop, Env.int, hl]; cases r <;> simp [number] <;> omega
        · simp only [SVal.Ok, Env.Knows, locClass, hkind, hl]
          refine ⟨fun a ha => ?_, ?_⟩
          · obtain ⟨items, hi⟩ := harr a ha; exact ⟨_, hi, trivial⟩
          · intro b k h; simp only [locItems, hkind, Option.some.injEq, Prod.mk.injEq] at h; obtain ⟨rfl, rfl⟩ := h; exact harr
  exact main _ _ 0 vs known hA (by simp) (by simp) h

theorem initial_rep {path : List (Term × Bool)} {rule : Option Compared} (hp : PathOk E path) (hu : ∀ r, rule = some r → E.rule = some r) :
    Rep E ⟨[], [], [], path, [], rule⟩ E.world where
  size := rfl
  old := fun a exact types values h => ⟨values, h, fun _ => rfl⟩
  delegates := fun _ _ _ h => h
  arrays := fun _ _ _ _ h => h
  iterators := fun _ _ h => h
  comparers := fun _ _ _ h => h
  rule := hu
  news := fun n o h => by simp at h
  statics := fun _ => rfl
  newsOk := fun o h => by cases h
  writesOk := fun e h => by cases h
  staticsOk := fun e h => by cases h
  path := hp

/-- The conditions of a rule give the rule. -/
theorem conditions_sound {c : Contract} {p : Program} (fuel : Nat)
    (h : ∀ args w, w.Ok p.image → (conditions c p fuel).holds { image := p.image, params := c.params, args := args, world := w }) : Holds c p := by
  intro args W hW hA hthis hreq
  have h := h args W hW
  generalize hEdef : ({ image := p.image, params := c.params, args := args, world := W } : Env) = E at h
  have hi : p.image = E.image := by rw [← hEdef]
  have hparams : c.params = E.params := by rw [← hEdef]
  have hargs : args = E.args := by rw [← hEdef]
  have hworld : W = E.world := by rw [← hEdef]
  unfold conditions at h
  split at h
  case h_2 => exact h.elim
  rename_i vs known m hstart hm
  split at h
  · exact h.elim
  rename_i hitems
  have hread (v : View) : c.read p.image v = c.observe.map (·.read p.image v) := by
    simp only [Contract.read]; cases hc : c.items <;> simp_all
  rw [hread] at hreq
  rw [hparams] at hstart
  obtain ⟨hknown, hden, hok⟩ := start_sound (by rw [← hEdef]; exact hA) hstart
  replace h := h hknown
  have htrue : E.prop (thisTerm m.isStatic vs) := by
    unfold thisTerm
    split
    · split
      · simp [Env.prop]
      · rename_i l rest hs
        simp only [Env.prop, isNull_iff]
        intro hl
        have := hthis (by simp [hm, hs])
        rw [hargs, ← hden] at this
        simp [SVal.den, hl] at this
    · simp [Env.prop]
  replace h := h htrue
  have hp0 : PathOk E (learn [] (thisTerm m.isStatic vs) true) :=
    learn_sound (by intro e he; cases he) (by simpa using htrue)
  have hE : E.world.Ok E.image := by rw [← hEdef]; exact hW
  rw [hparams] at h
  obtain ⟨env, w1, hs1, hr1, h, henv⟩ := observeAll_sound hi hE (result := none) (initial_rep hp0 (by intro r h; cases h)) (hok _) (by intro u hu; cases hu) h
  have hview (W' : World) (r : Option SVal) : viewOf E vs W' r = ⟨args, W.heap, W'.heap, r.map (SVal.den E)⟩ := by
    simp only [viewOf, hden, hargs, hworld]
  rw [hview, ← hworld, ← hi] at henv
  split at h
  case h_2 => exact h.elim
  rename_i d v htr
  have hmeans := translate_sound (r := none) henv (by intro ty t h; cases h) c.requires htr
  have hdv : E.prop (d.mkAnd v) := by
    by_cases hd : E.prop d
    · obtain ⟨x, hx, b, rfl, hb⟩ := hmeans.1 hd
      unfold Selvage.Holds at hreq
      simp only [Option.map_none] at hx
      rw [hreq] at hx; cases hx
      simp [hd, ← hb]
    · obtain ⟨e, he⟩ := hmeans.2 hd
      unfold Selvage.Holds at hreq
      simp only [Option.map_none] at he
      rw [hreq] at he; cases he
  replace h := h hdv
  obtain ⟨f, hf, hfok, h⟩ := enterVC_sound (hok w1.news.length) h
  have hs2 : w1.Same { w1 with path := learn w1.path (d.mkAnd v) true } := ⟨rfl, rfl, rfl, rfl⟩
  have hr2 := hr1.same hs2 (learn_sound hr1.path (by simpa using hdv))
  obtain ⟨n, r, w3, W3, hrun, hr3, hrok, _, h⟩ := run_sound fuel hi hE (by intro r h; rw [← hEdef] at h; cases h) hr2 hfok h
  obtain ⟨env', w4, _, _, h, henv'⟩ := observeAll_sound hi hE hr3 (hok _) hrok h
  rw [hview, ← hi] at henv'
  refine ⟨f.den E, n, r.map (SVal.den E), W3, by rw [hargs, ← hden]; exact hf, by rw [hworld]; exact hrun, ?_⟩
  rw [hread]
  split at h
  case h_2 => exact h.elim
  rename_i t ht
  split at h
  case h_2 => exact h.elim
  rename_i d' v' htr'
  have hmeans' := translate_sound henv' (scalar_sound hrok ht) c.ensures htr'
  have hfin := (prop_mkAnd E _ _).mp h
  obtain ⟨x, hx, b, rfl, hb⟩ := hmeans'.1 hfin.1
  unfold Selvage.Holds
  rw [hx, hb.mpr hfin.2]

theorem obligation {c : Contract} {body : Image} (p : Program) (fuel : Nat) (hload : load body = some p)
    (hvalid : p.valid = true)
    (htypes : (body.method body.entry).any (fun m => m.params == c.params && m.returns == c.returns) = true)
    (h : ∀ args w, w.Ok p.image → (conditions c p fuel).holds { image := p.image, params := c.params, args := args, world := w }) : c.Obligation body :=
  ⟨p, hload, hvalid, htypes, conditions_sound fuel h⟩

end Selvage.Program
